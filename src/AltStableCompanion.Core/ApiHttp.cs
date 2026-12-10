using System.Net;

namespace AltStableCompanion.Core;

/// <summary>
/// One request to an API the player's own client is used with (Battle.net, Warcraft Logs): the
/// app's User-Agent, a deadline, no redirects (the handler's), a capped body. The status, the
/// body of a 200 (and of an answer with the status <c>errorBodyOn</c>, when it can be read), the
/// Retry-After of any answer, or a problem that names the host at most: never a header, so never
/// a secret or a token.
/// </summary>
internal static class ApiHttp
{
    public const int ErrorBytes = 16 * 1024;

    public static async Task<(int Code, byte[]? Body, TimeSpan? RetryAfter, string? Problem)> SendAsync(Func<HttpMessageHandler> handler,
        string version, HttpRequestMessage request, int maxBytes, TimeSpan timeout, CancellationToken ct, int? errorBodyOn = null)
    {
        request.Headers.UserAgent.ParseAdd("AltStableCompanion/" + ArmoryClient.SafeVersion(version));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        using var http = new HttpClient(handler(), disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            var code = (int)response.StatusCode;
            var retry = ArmoryClient.RetryAfter(response, response.Headers.Date);
            if (code != (int)HttpStatusCode.OK)
            {
                // An error's body is read only where the caller looks at what it says, and only a
                // short one. One that stalls or breaks is not read: the answer is still this status
                // and its Retry-After (Codex on #111).
                byte[]? said = null;
                if (code == errorBodyOn && response.Content.Headers.ContentLength is null or <= ErrorBytes)
                {
                    try
                    {
                        said = await ArmoryClient.ReadCapped(response.Content, ErrorBytes, deadline.Token);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                    }
                    catch (Exception ex) when (ex is HttpRequestException or IOException)
                    {
                    }
                }
                return (code, said, retry, null);
            }
            if (response.Content.Headers.ContentLength > maxBytes) return (0, null, null, "the answer is too big");
            var body = await ArmoryClient.ReadCapped(response.Content, maxBytes, deadline.Token);
            return body is null ? (0, null, null, "the answer is too big") : (code, body, null, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (0, null, null, $"no answer within {timeout.TotalSeconds:0} seconds");
        }
        catch (HttpRequestException ex)
        {
            // The message names the host at most: never a header.
            return (0, null, null, ex.Message);
        }
    }
}
