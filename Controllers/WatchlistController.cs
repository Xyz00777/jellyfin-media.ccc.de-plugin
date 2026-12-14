using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.MediaCccDe.Api;
using Jellyfin.Plugin.MediaCccDe.Models;
using Jellyfin.Plugin.MediaCccDe.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.MediaCccDe.Controllers
{
    [ApiController]
    [Route("media_ccc/watchlist/page")]
    [AllowAnonymous]
    public sealed class WatchlistController : Controller
    {
        private readonly IUserDataManager _userDataManager;
        private readonly IMediaCccApiClient _apiClient;
        private readonly IConferenceScheduleCache _scheduleCache;
        private readonly IWatchlistDownloadService _downloadService;
        private readonly UserPageSession _userPageSession;
        private readonly JellyfinIdentityVerifier _identityVerifier;

        public WatchlistController(
            IUserDataManager userDataManager,
            IMediaCccApiClient apiClient,
            IConferenceScheduleCache scheduleCache,
            IWatchlistDownloadService downloadService,
            IServiceProvider serviceProvider,
            JellyfinIdentityVerifier identityVerifier)
        {
            _userDataManager = userDataManager ?? throw new ArgumentNullException(nameof(userDataManager));
            _apiClient = apiClient ?? throw new ArgumentNullException(nameof(apiClient));
            _scheduleCache = scheduleCache ?? throw new ArgumentNullException(nameof(scheduleCache));
            _downloadService = downloadService ?? throw new ArgumentNullException(nameof(downloadService));
            ArgumentNullException.ThrowIfNull(serviceProvider);
            _userPageSession = serviceProvider.GetRequiredService<UserPageSession>();
            _identityVerifier = identityVerifier ?? throw new ArgumentNullException(nameof(identityVerifier));
        }

        [HttpGet]
        public async Task<IActionResult> Get(CancellationToken cancellationToken)
        {
            var language = PluginLanguage.Resolve(Request);
            var translations = Translations.For(language);
            var identity = await _userPageSession.ResolveAsync(Request, cancellationToken).ConfigureAwait(false);
            if (identity is null)
            {
                var error = Request.Cookies.ContainsKey("ccc_media_user")
                    ? translations["userSettings.error.sessionExpired"]
                    : null;
                return Content(WatchlistPageHtml.Render(null, null, null, error, language, translations), "text/html");
            }

            try
            {
                await _userDataManager.EnsureLoadedAsync(identity.Id).ConfigureAwait(false);

                var conferences = await _scheduleCache.GetConferencesAsync(cancellationToken).ConfigureAwait(false);
                var acronyms = conferences
                    .GroupBy(conference => conference.Id)
                    .ToDictionary(group => group.Key, group => group.First().Acronym);

                using var gate = new SemaphoreSlim(8);
                var fetched = await Task.WhenAll(_userDataManager.GetWatchlist(identity.Id).Select(async eventGuid =>
                {
                    await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                    try
                    {
                        return await _apiClient.GetEventAsync(eventGuid, cancellationToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        gate.Release();
                    }
                })).ConfigureAwait(false);

                var events = new List<WatchlistPageItem>(fetched.Length);
                foreach (var item in fetched)
                {
                    if (item is null)
                    {
                        continue;
                    }

                    acronyms.TryGetValue(item.ConferenceId, out var acronym);
                    events.Add(new WatchlistPageItem(item.Guid, item.Title, acronym));
                }

                var queue = await _downloadService.GetUserQueueAsync(identity.Id).ConfigureAwait(false);
                return Content(WatchlistPageHtml.Render(identity.Name, events, queue, null, language, translations), "text/html");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                return Content(
                    WatchlistPageHtml.Render(identity.Name, null, null, translations["watchlist.error.load"], language, translations),
                    "text/html");
            }
        }

        [HttpPost("identify")]
        public async Task<IActionResult> Identify(CancellationToken cancellationToken)
        {
            var language = PluginLanguage.Resolve(Request);
            var translations = Translations.For(language);

            if (!CredentialTransportGuard.AllowsCredentialSubmission(Request))
            {
                return StatusCode(StatusCodes.Status426UpgradeRequired, translations["userSettings.error.httpsRequired"]);
            }

            var (username, password) = _userPageSession.ReadCredentials(Request);
            var identity = await _identityVerifier.VerifyAsync(username, password, cancellationToken).ConfigureAwait(false);
            if (identity is null)
            {
                return Content(WatchlistPageHtml.Render(null, null, null, translations["userSettings.error.keyRejected"], language, translations), "text/html");
            }

            await _userDataManager.EnsureLoadedAsync(identity.Id).ConfigureAwait(false);
            _userDataManager.SetUserName(identity.Id, identity.Name);
            await _userDataManager.PersistAsync(identity.Id).ConfigureAwait(false);
            await _userPageSession.IssueCookieAsync(Response, Request, identity.Id, cancellationToken).ConfigureAwait(false);
            return Redirect(WatchlistPageHtml.PagePath + "?lang=" + language);
        }

        [HttpPost("start")]
        public async Task<IActionResult> Start(CancellationToken cancellationToken)
        {
            var identity = await _userPageSession.ResolveAsync(Request, cancellationToken).ConfigureAwait(false);
            if (identity is null)
            {
                return Redirect(WatchlistPageHtml.PagePath + "?lang=" + PluginLanguage.Resolve(Request));
            }

            await _userDataManager.EnsureLoadedAsync(identity.Id).ConfigureAwait(false);
            foreach (var eventGuid in _userDataManager.GetWatchlist(identity.Id))
            {
                try
                {
                    await _downloadService.EnqueueAsync(identity.Id, eventGuid, cancellationToken).ConfigureAwait(false);
                }
                catch (DownloadQuotaExceededException)
                {
                    // One refusal must not abandon the rest of the watchlist; the next
                    // visit shows the queue with whatever fit under the limits.
                    break;
                }
            }

            return Redirect(WatchlistPageHtml.PagePath + "?lang=" + PluginLanguage.Resolve(Request));
        }

        [HttpPost("remove")]
        public async Task<IActionResult> Remove(CancellationToken cancellationToken)
        {
            var identity = await _userPageSession.ResolveAsync(Request, cancellationToken).ConfigureAwait(false);
            if (identity is null)
            {
                return Redirect(WatchlistPageHtml.PagePath + "?lang=" + PluginLanguage.Resolve(Request));
            }

            var eventGuid = Request.Form["eventGuid"].ToString();
            if (string.IsNullOrWhiteSpace(eventGuid) || eventGuid.Length > 256)
            {
                return BadRequest();
            }

            await _userDataManager.EnsureLoadedAsync(identity.Id).ConfigureAwait(false);
            if (_userDataManager.IsOnWatchlist(identity.Id, eventGuid))
            {
                _userDataManager.RemoveFromWatchlist(identity.Id, eventGuid);
                await _userDataManager.PersistAsync(identity.Id).ConfigureAwait(false);
            }

            return Redirect(WatchlistPageHtml.PagePath + "?lang=" + PluginLanguage.Resolve(Request));
        }

        [HttpPost("retry")]
        public async Task<IActionResult> Retry(CancellationToken cancellationToken)
        {
            var identity = await _userPageSession.ResolveAsync(Request, cancellationToken).ConfigureAwait(false);
            if (identity is null)
            {
                return Redirect(WatchlistPageHtml.PagePath + "?lang=" + PluginLanguage.Resolve(Request));
            }

            var eventGuid = Request.Form["eventGuid"].ToString();
            if (string.IsNullOrWhiteSpace(eventGuid) || eventGuid.Length > 256)
            {
                return BadRequest();
            }

            await _userDataManager.EnsureLoadedAsync(identity.Id).ConfigureAwait(false);
            if (!_userDataManager.IsOnWatchlist(identity.Id, eventGuid))
            {
                return NotFound();
            }

            await _downloadService.EnqueueAsync(identity.Id, eventGuid, cancellationToken).ConfigureAwait(false);
            return Redirect(WatchlistPageHtml.PagePath + "?lang=" + PluginLanguage.Resolve(Request));
        }
    }
}
