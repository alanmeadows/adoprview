using System.Diagnostics;
using System.Net;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace AdoPrView;

public sealed class AdoException(string message, HttpStatusCode? status = null) : Exception(message)
{
    public HttpStatusCode? Status { get; } = status;
}

// Thrown when a caller's beforeSend check declines a request after throttle/token waits; nothing was sent.
sealed class AdoRequestSkippedException() : Exception("The request was skipped before it was sent.");

sealed class TokenProvider
{
    const string AdoResource = "499b84ac-1321-427f-aa17-267ca6975798";
    readonly SemaphoreSlim _lock = new(1, 1);
    AuthenticationHeaderValue? _header;
    DateTimeOffset _expires;

    public async Task<AuthenticationHeaderValue> GetAsync(bool force = false)
    {
        await _lock.WaitAsync();
        try
        {
            if (!force && _header != null && DateTimeOffset.UtcNow < _expires) return _header;
            var pat = Environment.GetEnvironmentVariable("AZURE_DEVOPS_EXT_PAT") ?? Environment.GetEnvironmentVariable("AZURE_DEVOPS_PAT");
            if (!string.IsNullOrWhiteSpace(pat))
            {
                _header = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes(":" + pat)));
                _expires = DateTimeOffset.MaxValue;
                return _header;
            }
            var psi = new ProcessStartInfo("cmd.exe", $"/d /c az account get-access-token --resource {AdoResource} -o json")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var p = Process.Start(psi)!;
            var stdout = await p.StandardOutput.ReadToEndAsync();
            var stderr = await p.StandardError.ReadToEndAsync();
            await p.WaitForExitAsync();
            if (p.ExitCode != 0)
                throw new AdoException("Azure CLI could not get an ADO token. Run 'az login'. " + stderr.Trim());
            var j = JsonNode.Parse(stdout)!;
            _header = new AuthenticationHeaderValue("Bearer", j["accessToken"]!.GetValue<string>());
            var exp = j["expires_on"]?.GetValue<long?>();
            _expires = exp is long e ? DateTimeOffset.FromUnixTimeSeconds(e).AddMinutes(-5) : DateTimeOffset.UtcNow.AddMinutes(40);
            return _header;
        }
        finally { _lock.Release(); }
    }
}

public sealed class AdoClient
{
    readonly HttpClient _http;
    readonly Func<bool, Task<AuthenticationHeaderValue>> _getToken;
    readonly SemaphoreSlim _throttle = new(8, 8);
    readonly SemaphoreSlim _dispatch = new(1, 1);
    readonly object _paceGate = new();
    readonly TimeSpan _dispatchSpacing;
    DateTimeOffset _nextDispatch;
    DateTimeOffset _notBefore;

    public AdoClient() : this(new HttpClient(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5), AutomaticDecompression = DecompressionMethods.All, AllowAutoRedirect = false,
    }) { Timeout = TimeSpan.FromSeconds(60) }, new TokenProvider().GetAsync, TimeSpan.FromMilliseconds(75)) { }

    internal AdoClient(HttpClient http, Func<bool, Task<AuthenticationHeaderValue>> getToken, TimeSpan dispatchSpacing = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(dispatchSpacing, TimeSpan.Zero);
        _http = http;
        _getToken = getToken;
        _dispatchSpacing = dispatchSpacing;
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("AdoPrView/0.1");
    }

    public Task<JsonNode> GetAsync(string url, CancellationToken ct = default) => SendJsonAsync(HttpMethod.Get, url, null, ct);
    internal async Task<string> GetGitAuthorizationAsync(CancellationToken ct) =>
        (await _getToken(false).WaitAsync(ct)).ToString();
    internal async Task<JsonNode> GetBoundedJsonAsync(string url, int maxBytes, CancellationToken ct)
    {
        using var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, url)
            { Headers = { Accept = { new("application/json") } } }, ct, buffer: false);
        if (response.Content.Headers.ContentLength > maxBytes)
            throw new InvalidDataException("ADO response exceeds the explanation size limit.");
        await using var input = await response.Content.ReadAsStreamAsync(ct);
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = await input.ReadAsync(buffer, ct)) > 0)
        {
            if (output.Length + read > maxBytes)
                throw new InvalidDataException("ADO response exceeds the explanation size limit.");
            output.Write(buffer, 0, read);
        }
        return JsonNode.Parse(output.ToArray()) ?? throw new InvalidDataException("ADO returned empty JSON.");
    }
    public Task<JsonNode> PatchAsync(string url, JsonNode body, CancellationToken ct = default) => SendJsonAsync(HttpMethod.Patch, url, body, ct);
    internal async Task PatchOnceAsync(string url, JsonNode body, Func<bool>? beforeSend = null)
    {
        using var response = await SendAsync(() => JsonRequest(HttpMethod.Patch, url, body),
            default, retry: false, buffer: false, beforeSend: beforeSend);
    }
    internal Task<JsonNode> PutOnceAsync(string url, JsonNode body) => SendJsonAsync(HttpMethod.Put, url, body, default, retry: false);
    internal Task<JsonNode> PostOnceAsync(string url, JsonNode body, CancellationToken ct) => SendJsonAsync(HttpMethod.Post, url, body, ct, retry: false);
    public async Task DeleteAsync(string url, CancellationToken ct = default)
    {
        using var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Delete, url), ct, retry: false);
    }

    public async Task<string> GetTextAsync(string url, CancellationToken ct = default)
    {
        using var resp = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, url) { Headers = { Accept = { new("text/plain") } } }, ct);
        return await resp.Content.ReadAsStringAsync(ct);
    }

    static HttpRequestMessage JsonRequest(HttpMethod method, string url, JsonNode? body)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.Accept.Add(new("application/json"));
        if (body != null) req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        return req;
    }

    async Task<JsonNode> SendJsonAsync(HttpMethod method, string url, JsonNode? body, CancellationToken ct, bool retry = true)
    {
        using var resp = await SendAsync(() => JsonRequest(method, url, body), ct, retry);
        var text = await resp.Content.ReadAsStringAsync(ct);
        return string.IsNullOrWhiteSpace(text) ? new JsonObject() : JsonNode.Parse(text)!;
    }

    async Task<HttpResponseMessage> DispatchAsync(HttpRequestMessage req, bool buffer, Func<bool>? beforeSend, CancellationToken ct)
    {
        Task<HttpResponseMessage> response;
        await _dispatch.WaitAsync(ct);
        try
        {
            while (true)
            {
                TimeSpan delay;
                lock (_paceGate)
                {
                    var now = DateTimeOffset.UtcNow;
                    delay = (_notBefore > _nextDispatch ? _notBefore : _nextDispatch) - now;
                    if (delay <= TimeSpan.Zero)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (beforeSend is not null && !beforeSend()) throw new AdoRequestSkippedException();
                        // Reserve from actual dispatch time, never from an expired slot after a cooldown.
                        _nextDispatch = DateTimeOffset.UtcNow + _dispatchSpacing;
                        response = _http.SendAsync(req, buffer ? HttpCompletionOption.ResponseContentRead : HttpCompletionOption.ResponseHeadersRead, ct);
                        break;
                    }
                }
                await Task.Delay(delay > TimeSpan.FromDays(1) ? TimeSpan.FromDays(1) : delay, ct);
            }
        }
        finally { _dispatch.Release(); }
        return await response;
    }

    void DeferRequests(TimeSpan delay)
    {
        if (delay <= TimeSpan.Zero) return;
        lock (_paceGate)
        {
            var until = DateTimeOffset.UtcNow + delay;
            if (until > _notBefore) _notBefore = until;
        }
    }

    async Task<HttpResponseMessage> SendAsync(Func<HttpRequestMessage> build, CancellationToken ct, bool retry = true, bool buffer = true, Func<bool>? beforeSend = null)
    {
        await _throttle.WaitAsync(ct);
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                using var req = build();
                req.Headers.Authorization = await _getToken(attempt > 0).WaitAsync(ct);
                var resp = await DispatchAsync(req, buffer, beforeSend, ct);
                var retryAfter = resp.Headers.RetryAfter;
                var delay = retryAfter?.Delta ?? retryAfter?.Date - DateTimeOffset.UtcNow;
                if (delay is { } pause) DeferRequests(pause);
                if (resp.IsSuccessStatusCode && resp.StatusCode != HttpStatusCode.NonAuthoritativeInformation) return resp;
                var status = resp.StatusCode;
                if (retry && attempt == 0 && status is HttpStatusCode.Unauthorized or HttpStatusCode.NonAuthoritativeInformation)
                {
                    resp.Dispose();
                    continue;
                }
                if (retry && attempt < 2 && ((int)status == 429 || (int)status >= 500))
                {
                    if (delay is null) DeferRequests(TimeSpan.FromSeconds(2 * (attempt + 1)));
                    resp.Dispose();
                    continue;
                }
                var err = await resp.Content.ReadAsStringAsync(ct);
                resp.Dispose();
                string msg;
                try { msg = JsonNode.Parse(err)?["message"]?.GetValue<string>() ?? err; } catch { msg = err; }
                if (msg.Length > 400) msg = msg[..400];
                throw new AdoException($"{(int)status} {status}: {msg}", status);
            }
        }
        finally { _throttle.Release(); }
    }
}
