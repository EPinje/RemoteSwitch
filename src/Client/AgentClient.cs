using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using RemoteSwitch.Shared;

namespace RemoteSwitch.Client;

public class SwitchException(string message) : Exception(message);

/// <summary>The home PC can't do this right now (e.g. nobody is signed in on its screen). Not a fault.</summary>
public sealed class HomeUnavailableException(string message) : SwitchException(message);

/// <summary>Talks to the home agent over Tailscale.</summary>
public sealed class AgentClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly string _base;

    public AgentClient(ClientConfig cfg)
    {
        cfg.RequireHost();
        var token = cfg.GetToken() ?? throw new SwitchException("No agent token set. Open Settings and paste it.");
        _base = $"http://{cfg.HostAddress}:{cfg.AgentPort}";
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    public Task<StatusDto> GetStatusAsync(CancellationToken ct = default) =>
        SendAsync<StatusDto>(HttpMethod.Get, Protocol.StatusPath, ct);

    public Task<ToConsoleResultDto> ToConsoleAsync(CancellationToken ct = default) =>
        SendAsync<ToConsoleResultDto>(HttpMethod.Post, Protocol.ToConsolePath, ct);

    public Task<LockResultDto> LockAsync(CancellationToken ct = default) =>
        SendAsync<LockResultDto>(HttpMethod.Post, Protocol.LockPath, ct);

    public async Task<long> ClipboardSeqAsync(CancellationToken ct = default) =>
        (await SendAsync<ClipboardDto>(HttpMethod.Get, Protocol.ClipboardSeqPath, ct)).Seq;

    public Task<ClipboardDto> GetClipboardAsync(CancellationToken ct = default) =>
        SendAsync<ClipboardDto>(HttpMethod.Get, Protocol.ClipboardPath, ct);

    public async Task<long> SetClipboardAsync(string text, CancellationToken ct = default) =>
        (await SendAsync<ClipboardDto>(HttpMethod.Put, Protocol.ClipboardPath, ct, JsonContent.Create(new ClipboardSetDto(text), options: Protocol.Json))).Seq;

    private async Task<T> SendAsync<T>(HttpMethod method, string path, CancellationToken ct, HttpContent? content = null)
    {
        HttpResponseMessage resp;
        try
        {
            resp = await _http.SendAsync(new HttpRequestMessage(method, _base + path) { Content = content }, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw new SwitchException($"Home agent not reachable at {_base}. Is the home PC on and Tailscale connected?");
        }

        using (resp)
        {
            switch (resp.StatusCode)
            {
                case HttpStatusCode.Unauthorized:
                    throw new SwitchException("Home agent rejected the token. Check it in Settings.");
                case HttpStatusCode.TooManyRequests:
                    throw new SwitchException("Too many wrong tokens: the home agent is locked for 5 minutes.");
                case HttpStatusCode.Forbidden:
                    throw new SwitchException("Home agent refused this address (only Tailscale peers are allowed).");
                case HttpStatusCode.RequestEntityTooLarge:
                    throw new SwitchException("Clipboard text is too large (max 1 million characters).");
                case HttpStatusCode.NotFound:
                    throw new SwitchException("The home agent is an older version. Update it with install-agent.ps1.");
            }

            if (!resp.IsSuccessStatusCode)
            {
                var detail = ProblemDetail(await resp.Content.ReadAsStringAsync(ct));
                if (resp.StatusCode == HttpStatusCode.ServiceUnavailable)
                    throw new HomeUnavailableException(detail ?? "The home PC can't do that right now.");
                throw new SwitchException(detail is null
                    ? $"Home agent error {(int)resp.StatusCode}."
                    : $"Home PC: {detail}");
            }

            return await resp.Content.ReadFromJsonAsync<T>(Protocol.Json, ct)
                   ?? throw new SwitchException("Home agent sent an empty answer.");
        }
    }

    /// <summary>Pulls the readable "detail" out of an error reply, if there is one.</summary>
    private static string? ProblemDetail(string body)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("detail", out var d) && d.GetString() is { Length: > 0 } s)
                return s.Length > 200 ? s[..200] + "…" : s;
        }
        catch (System.Text.Json.JsonException)
        {
            // not JSON
        }
        return null;
    }

    public void Dispose() => _http.Dispose();
}
