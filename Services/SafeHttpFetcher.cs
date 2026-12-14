using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.MediaCccDe.Services
{
    /// <summary>
    /// Issues an outbound GET or HEAD request and follows redirects itself, validating
    /// every hop as a public HTTPS address first. Automatic redirect handling must stay
    /// disabled on the client passed in, otherwise a trusted host could redirect the
    /// plugin at a private address without the validator ever seeing the target.
    /// </summary>
    internal static class SafeHttpFetcher
    {
        internal const int MaxRedirects = 5;

        public static async Task<HttpResponseMessage> SendAsync(
            HttpClient httpClient,
            HttpMethod method,
            string url,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(httpClient);
            ArgumentNullException.ThrowIfNull(method);

            if (string.IsNullOrWhiteSpace(url))
            {
                throw new ArgumentException("URL cannot be null or empty", nameof(url));
            }

            var current = url;

            for (var hop = 0; hop <= MaxRedirects; hop++)
            {
                await RemoteUrlValidator.ValidatePublicHttpsUrlAsync(current, cancellationToken).ConfigureAwait(false);

                using var request = new HttpRequestMessage(method, current);
                var response = await httpClient
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                    .ConfigureAwait(false);

                if (!IsRedirect(response.StatusCode))
                {
                    return response;
                }

                var location = response.Headers.Location;
                response.Dispose();

                if (location is null)
                {
                    throw new HttpRequestException("Redirect response without a location header.");
                }

                current = location.IsAbsoluteUri
                    ? location.AbsoluteUri
                    : new Uri(new Uri(current), location).AbsoluteUri;
            }

            throw new HttpRequestException($"Exceeded {MaxRedirects} redirects while fetching {url}.");
        }

        private static bool IsRedirect(HttpStatusCode statusCode) =>
            statusCode is HttpStatusCode.MovedPermanently
                or HttpStatusCode.Found
                or HttpStatusCode.SeeOther
                or HttpStatusCode.TemporaryRedirect
                or HttpStatusCode.PermanentRedirect;
    }
}
