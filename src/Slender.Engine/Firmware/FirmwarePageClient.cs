using System.Net;
using System.Text;

namespace Slender.Engine.Firmware;

/// <summary>
/// The answer to one look. <see cref="Body"/> is null when nothing usable came (a refused redirect, or too large), and also for a
/// refusal, whose body is not read.
/// </summary>
public sealed record FirmwarePageReply(int Status, string? Body, TimeSpan? RetryAfter = null, bool Challenge = false);

/// <summary>Asks for the notes page once. One is made for each look and disposed after it.</summary>
public interface IFirmwarePageClient : IDisposable
{
    Task<FirmwarePageReply> GetAsync(CancellationToken ct);
}

/// <summary>
/// One GET of <see cref="FirmwarePage.Url"/>. No cookies, no credentials, nothing about the user, PC or device: the only header
/// set is the user agent, "Slender/&lt;version&gt;". Redirects are followed here, only on support.logi.com over https and at most
/// three. One time limit covers every hop, headers and body; reading stops at <see cref="MaxBytes"/>.
/// </summary>
public sealed class FirmwarePageClient(string version, HttpMessageHandler? handler = null, TimeSpan? limit = null) : IFirmwarePageClient
{
    public const int MaxBytes = 2 * 1024 * 1024;
    public const int MaxRedirects = 3;
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);

    private readonly HttpClient _http = new(handler ?? CreateHandler()) { Timeout = Timeout.InfiniteTimeSpan };

    internal static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        Credentials = null,
        DefaultProxyCredentials = null,
        PreAuthenticate = false,
        ActivityHeadersPropagator = null, // no trace header
    };

    public async Task<FirmwarePageReply> GetAsync(CancellationToken ct)
    {
        using var all = CancellationTokenSource.CreateLinkedTokenSource(ct);
        all.CancelAfter(limit ?? Limit);
        var address = new Uri(FirmwarePage.Url);
        for (int redirects = 0; ; redirects++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            request.Headers.TryAddWithoutValidation("User-Agent", "Slender/" + version);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, all.Token).ConfigureAwait(false);
            int status = (int)response.StatusCode;
            if (status is 301 or 302 or 303 or 307 or 308)
            {
                if (redirects < MaxRedirects && response.Headers.Location is { } to && new Uri(address, to) is var next && Allowed(next))
                {
                    address = next;
                    continue;
                }

                return new FirmwarePageReply(status, null);
            }

            TimeSpan? retry = response.Headers.RetryAfter is { } after ? after.Delta ?? after.Date - DateTimeOffset.UtcNow : null;
            bool challenge = response.Headers.TryGetValues("cf-mitigated", out var marks) && marks.Contains("challenge");
            // A refusal is noted from its headers alone: a body that stalls must not lose it.
            string? body = status is 403 or 429 || challenge ? null : await ReadAsync(response.Content, all.Token).ConfigureAwait(false);
            return new FirmwarePageReply(status, body, retry, challenge);
        }
    }

    public void Dispose() => _http.Dispose();

    private static bool Allowed(Uri to) =>
        to.Scheme == Uri.UriSchemeHttps && to.Host == "support.logi.com" && to.IsDefaultPort && to.UserInfo.Length == 0;

    /// <summary>The body, or null when it is longer than <see cref="MaxBytes"/>, whatever it said its length was.</summary>
    private static async Task<string?> ReadAsync(HttpContent content, CancellationToken ct)
    {
        using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var kept = new MemoryStream();
        var buffer = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            if (kept.Length + read > MaxBytes) return null;
            kept.Write(buffer, 0, read);
        }

        return Encoding.UTF8.GetString(kept.GetBuffer(), 0, (int)kept.Length);
    }
}
