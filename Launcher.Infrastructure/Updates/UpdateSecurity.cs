using System.IO;
using Launcher.Application.Services;
using Launcher.Infrastructure.Network;
using System.Net;
using System.Net.Http;
using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Launcher.Infrastructure.Updates;

internal sealed class UpdateSecurityException(string message, Exception? innerException = null)
    : Exception(message, innerException);

internal sealed class UpdateSourceUnavailableException(string message, Exception? innerException = null)
    : Exception(message, innerException);

internal enum OfficialUpdateUriKind
{
    Manifest,
    Executable
}

internal static class OfficialUpdateHttp
{
    private const int MaxRedirects = 10;

    public static HttpClient CreateClient(TimeSpan timeout) =>
        NetworkHttpClientFactory.CreateApiClient(timeout, allowAutoRedirect: false);

    public static async Task<HttpResponseMessage> SendAsync(
        HttpClient client,
        Uri initialUri,
        OfficialUpdateUriKind kind,
        CancellationToken cancellationToken, ILogger? logger = null)
    {
        using var diagnosticRequest = DownloadDiagnostics.BeginRequest(logger);
        var stopwatch = Stopwatch.StartNew();
        ValidateInitialUri(initialUri, kind);
        var currentUri = initialUri;
        for (var redirectCount = 0; ; redirectCount++)
        {
            HttpResponseMessage response;
            logger?.LogInformation("Official update HTTP request started. Endpoint={Endpoint} Host={Host} RedirectCount={RedirectCount}", kind, currentUri.Host, redirectCount);
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, currentUri);
                response = await client.SendAsync(
                        request,
                        HttpCompletionOption.ResponseHeadersRead,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
            {
                throw new UpdateSourceUnavailableException("The update source timed out.", exception);
            }
            catch (HttpRequestException exception)
            {
                throw new UpdateSourceUnavailableException("The update source could not be reached.", exception);
            }

            logger?.LogInformation("Official update HTTP response. Endpoint={Endpoint} Host={Host} StatusCode={StatusCode} ContentLength={ContentLength} DurationMs={DurationMs}", kind, currentUri.Host, (int)response.StatusCode, response.Content.Headers.ContentLength, stopwatch.ElapsedMilliseconds);
            var finalUri = response.RequestMessage?.RequestUri ?? currentUri;
            try
            {
                ValidateRedirectUri(finalUri);
            }
            catch
            {
                response.Dispose();
                throw;
            }
            if (!IsRedirect(response.StatusCode))
            {
                if (!response.IsSuccessStatusCode)
                {
                    var statusCode = response.StatusCode;
                    response.Dispose();
                    throw SafeExceptionLog.Describe(new UpdateSourceUnavailableException("The update source returned an unsuccessful status."), "UpdateHttpStatus", ("StatusCode", (int)statusCode), ("Host", currentUri.Host));
                }
                return response;
            }

            if (redirectCount >= MaxRedirects)
            {
                response.Dispose();
                throw SafeExceptionLog.Describe(new UpdateSecurityException("The update source exceeded the redirect limit."), "ComponentValidation", ("Reason", "The update source exceeded the redirect limit."));
            }

            var location = response.Headers.Location;
            response.Dispose();
            if (location is null)
                throw SafeExceptionLog.Describe(new UpdateSecurityException("The update source returned a redirect without a location."), "ComponentValidation", ("Reason", "The update source returned a redirect without a location."));
            try
            {
                currentUri = location.IsAbsoluteUri ? location : new Uri(finalUri, location);
            }
            catch (UriFormatException exception)
            {
                throw SafeExceptionLog.Describe(
                    new UpdateSecurityException("The update source returned a malformed redirect location.", exception),
                    "ComponentValidation",
                    ("Reason", "The update source returned a malformed redirect location."));
            }
            ValidateRedirectUri(currentUri);
        }
    }

    public static async Task<byte[]> ReadLimitedBytesAsync(
        HttpResponseMessage response,
        int maximumBytes,
        CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength is > 0 and var length && length > maximumBytes)
            throw SafeExceptionLog.Describe(new UpdateSecurityException("The update response exceeded the size limit."), "ComponentValidation", ("Reason", "The update response exceeded the size limit."));
        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var destination = new MemoryStream(Math.Min(maximumBytes, 81920));
        var buffer = new byte[81920];
        while (true)
        {
            var read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
                return destination.ToArray();
            if (destination.Length + read > maximumBytes)
                throw SafeExceptionLog.Describe(new UpdateSecurityException("The update response exceeded the size limit."), "ComponentValidation", ("Reason", "The update response exceeded the size limit."));
            destination.Write(buffer, 0, read);
        }
    }

    public static void ValidateInitialUri(Uri uri, OfficialUpdateUriKind kind)
    {
        _ = kind;
        ValidateHttps(uri);
    }

    private static void ValidateRedirectUri(Uri uri) => ValidateHttps(uri);

    private static void ValidateHttps(Uri uri)
    {
        if (!uri.IsAbsoluteUri
            || !uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(uri.Host))
        {
            throw SafeExceptionLog.Describe(
                new UpdateSecurityException("Only HTTPS update URLs are allowed."),
                "ComponentValidation",
                ("Reason", "Only HTTPS update URLs are allowed."));
        }
    }

    private static bool IsRedirect(HttpStatusCode statusCode) => statusCode is
        HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect or HttpStatusCode.RedirectMethod
        or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;
}
