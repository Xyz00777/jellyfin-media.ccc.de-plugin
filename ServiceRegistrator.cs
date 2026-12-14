using System;
using System.IO;
using System.Net.Http.Headers;
using Jellyfin.Plugin.MediaCccDe.Api;
using Jellyfin.Plugin.MediaCccDe.Controllers;
using Jellyfin.Plugin.MediaCccDe.Providers;
using Jellyfin.Plugin.MediaCccDe.Services;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.Subtitles;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MediaCccDe;

public class ServiceRegistrator : IPluginServiceRegistrator
{
    internal const string ImageClientName = "MediaCccImages";

    private const string ArchiveFolderName = "archive";

    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddHttpClient("MediaCccApi", client =>
        {
            client.BaseAddress = new Uri("https://api.media.ccc.de/public/");
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            client.DefaultRequestHeaders.UserAgent.ParseAdd($"MediaCccDe/{Plugin.PluginVersion}");
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            AllowAutoRedirect = false
        });

        serviceCollection.AddSingleton<IMediaCccApiClient, MediaCccApi>();
        serviceCollection.AddSingleton<IConferenceScheduleCache, ConferenceScheduleCache>();
        serviceCollection.AddSingleton<IRecordingSelector, RecordingSelector>();
        serviceCollection.AddSingleton<IStrmGenerator>(sp =>
        {
            var apiClient = sp.GetRequiredService<IMediaCccApiClient>();
            var recordingSelector = sp.GetRequiredService<IRecordingSelector>();
            var httpClientFactory = sp.GetRequiredService<IHttpClientFactory>();
            var appPaths = sp.GetRequiredService<IApplicationPaths>();
            var archivePath = Path.Combine(appPaths.PluginConfigurationsPath, ArchiveFolderName);
            var configurationProvider = sp.GetRequiredService<Func<PluginConfiguration>>();
            var logger = sp.GetRequiredService<ILogger<StrmGenerator>>();
            return new StrmGenerator(apiClient, recordingSelector, httpClientFactory, archivePath, configurationProvider, logger);
        });
        serviceCollection.AddSingleton<ISyncLogger, SyncLogger>();
        serviceCollection.AddSingleton<PluginInstanceResolver, PluginInstanceResolver>();
        serviceCollection.AddHttpClient(Providers.MediaCccSubtitleProvider.SubtitleClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.UserAgent.ParseAdd($"MediaCccDe/{Plugin.PluginVersion}");
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            AllowAutoRedirect = false
        });
        serviceCollection.AddHttpClient(FileService.DownloadClientName, client =>
        {
            client.Timeout = TimeSpan.FromMinutes(30);
            client.DefaultRequestHeaders.UserAgent.ParseAdd($"MediaCccDe/{Plugin.PluginVersion}");
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            // Redirects are followed and re-validated by SafeHttpFetcher.
            AllowAutoRedirect = false
        });
        serviceCollection.AddHttpClient(ImageClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.UserAgent.ParseAdd($"MediaCccDe/{Plugin.PluginVersion}");
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            AllowAutoRedirect = false
        });
        serviceCollection.AddSingleton(sp =>
        {
            var httpClientFactory = sp.GetRequiredService<IHttpClientFactory>();
            return new JellyfinIdentityVerifier(httpClientFactory, ResolveLocalApiBaseUrl(applicationHost));
        });
        serviceCollection.AddHttpClient(JellyfinIdentityVerifier.VerificationClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(15);
        });
        serviceCollection.AddSingleton(sp => new SettingsAccessTokenStore(
            sp.GetRequiredService<IApplicationPaths>().PluginConfigurationsPath));
        serviceCollection.AddSingleton<IUserDataManager, UserDataManager>();
        serviceCollection.AddSingleton<UserPageSession>();
        serviceCollection.AddSingleton<IUserLibraryService, UserLibraryService>();
        serviceCollection.AddSingleton<IStorageGuard, StorageGuard>();
        serviceCollection.AddSingleton<IDownloadQueue, DownloadQueue>();
        serviceCollection.AddSingleton<IFileService, FileService>();
        serviceCollection.AddSingleton<IWatchlistDownloadService, WatchlistDownloadService>();
        serviceCollection.AddSingleton<SyncService>();
        serviceCollection.AddSingleton<ISyncTrigger>(sp => sp.GetRequiredService<SyncService>());

        serviceCollection.AddSingleton<Func<PluginConfiguration>>(sp =>
        {
            var pluginManager = sp.GetRequiredService<IPluginManager>();
            return () =>
            {
                var local = pluginManager.GetPlugin(Plugin.PluginGuid, Plugin.PluginVersion);
                return (local?.Instance as Plugin)?.Configuration ?? new PluginConfiguration();
            };
        });

        serviceCollection.AddHostedService<PluginDataInitializationService>();
        serviceCollection.AddHostedService<LibrarySetupService>();
        serviceCollection.AddHostedService(sp => sp.GetRequiredService<SyncService>());
        serviceCollection.AddHostedService<DownloadService>();

        RegisterProviders(serviceCollection);
    }

    private static string ResolveLocalApiBaseUrl(IServerApplicationHost applicationHost)
    {
        var useHttps = applicationHost.HttpPort <= 0 && applicationHost.HttpsPort > 0;
        var scheme = useHttps ? Uri.UriSchemeHttps : Uri.UriSchemeHttp;
        var port = useHttps ? applicationHost.HttpsPort : applicationHost.HttpPort;
        if (port <= 0)
        {
            port = 8096;
        }

        var url = applicationHost.GetLocalApiUrl("127.0.0.1", scheme, port);
        return string.IsNullOrWhiteSpace(url)
            ? $"{scheme}://127.0.0.1:{port}"
            : url;
    }

    private static void RegisterProviders(IServiceCollection serviceCollection)
    {
        // Jellyfin instantiates IRemoteMetadataProvider implementations on its own, but
        // image providers are only ever discovered through DI, and only IRemoteImageProvider
        // exposes the GetImages call that Jellyfin uses to discover artwork per item.
        serviceCollection.TryAddEnumerable(
            ServiceDescriptor.Singleton<IRemoteMetadataProvider<Series, SeriesInfo>, MediaCccSeriesProvider>());
        serviceCollection.TryAddEnumerable(
            ServiceDescriptor.Singleton<IRemoteMetadataProvider<Episode, EpisodeInfo>, MediaCccEpisodeProvider>());
        serviceCollection.TryAddEnumerable(
            ServiceDescriptor.Singleton<IRemoteImageProvider, MediaCccSeriesProvider>());
        serviceCollection.TryAddEnumerable(
            ServiceDescriptor.Singleton<IRemoteImageProvider, MediaCccEpisodeProvider>());
        serviceCollection.TryAddEnumerable(
            ServiceDescriptor.Singleton<ISubtitleProvider, MediaCccSubtitleProvider>());
    }
}
