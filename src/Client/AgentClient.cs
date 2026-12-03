using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using RemoteSwitch.Shared;

namespace RemoteSwitch.Client;

public class SwitchException(string message) : Exception(message);

/// <summary>The host PC can't do this right now (e.g. nobody is signed in on its screen). Not a fault.</summary>
public sealed class HostUnavailableException(string message) : SwitchException(message);

/// <summary>The host agent doesn't know this request (it's an older version).</summary>
public sealed class AgentTooOldException(string message) : SwitchException(message);

/// <summary>Talks to the host agent over Tailscale.</summary>
public sealed class AgentClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly string _base;

    public AgentClient(ClientConfig cfg)
    {
        cfg.RequireHost();
        var token = cfg.GetToken() ?? throw new SwitchException("No agent token set. Open Settings and paste it.");
        _base = $"http://{cfg.HostAddress}:{cfg.AgentPort}";
        _http = new HttpClient(TailscaleOnlyHandler(cfg.HostAddress)) { Timeout = TimeSpan.FromSeconds(8) };
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    public Task<StatusDto> GetStatusAsync(CancellationToken ct = default) =>
        SendAsync<StatusDto>(HttpMethod.Get, Protocol.StatusPath, ct);

    public Task<ToConsoleResultDto> ToConsoleAsync(CancellationToken ct = default) =>
        SendAsync<ToConsoleResultDto>(HttpMethod.Post, Protocol.ToConsolePath, ct);

    /// <summary>Asks the agent to remember the live Remote Desktop session. Null when the agent is too old for this.</summary>
    public async Task<PrepareResultDto?> PrepareToConsoleAsync(CancellationToken ct = default)
    {
        try
        {
            return await SendAsync<PrepareResultDto>(HttpMethod.Post, Protocol.PrepareToConsolePath, ct);
        }
        catch (AgentTooOldException)
        {
            return null;
        }
    }

    /// <summary>Tells the agent a stream is running. False when the agent is too old to know about it.</summary>
    public async Task<bool> KeepAliveAsync(CancellationToken ct = default)
    {
        try
        {
            await SendAsync<LeaseDto>(HttpMethod.Post, Protocol.StreamKeepAlivePath, ct);
            return true;
        }
        catch (AgentTooOldException)
        {
            return false;
        }
    }

    /// <summary>Tells the agent the stream ended on purpose, so it does not lock by itself.</summary>
    public async Task EndStreamAsync(CancellationToken ct = default)
    {
        try
        {
            await SendAsync<LeaseDto>(HttpMethod.Post, Protocol.StreamEndPath, ct);
        }
        catch (AgentTooOldException)
        {
            // older agent: it has no lease to end
        }
    }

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
            if (ex.Message.Contains("Tailscale is not connected") || ex.InnerException?.Message.Contains("Tailscale is not connected") == true)
                throw new SwitchException("Tailscale is not connected on this PC. Connect it and try again.");
            throw new SwitchException($"Host agent not reachable at {_base}. Is the host PC on and Tailscale connected?");
        }

        using (resp)
        {
            switch (resp.StatusCode)
            {
                case HttpStatusCode.Unauthorized:
                    throw new SwitchException("Host agent rejected the token. Check it in Settings.");
                case HttpStatusCode.TooManyRequests:
                    throw new SwitchException("Too many wrong tokens: the host agent is locked for 5 minutes.");
                case HttpStatusCode.Forbidden:
                    throw new SwitchException("Host agent refused this address (only Tailscale peers are allowed).");
                case HttpStatusCode.RequestEntityTooLarge:
                    throw new SwitchException("Clipboard text is too large (max 1 million characters).");
                case HttpStatusCode.NotFound:
                    throw new AgentTooOldException("The host agent is an older version. Update it with install-agent.ps1.");
            }

            if (!resp.IsSuccessStatusCode)
            {
                var detail = ProblemDetail(await resp.Content.ReadAsStringAsync(ct));
                if (resp.StatusCode == HttpStatusCode.ServiceUnavailable)
                    throw new HostUnavailableException(detail ?? "The host PC can't do that right now.");
                throw new SwitchException(detail is null
                    ? $"Host agent error {(int)resp.StatusCode}."
                    : $"Host PC: {detail}");
            }

            return await resp.Content.ReadFromJsonAsync<T>(Protocol.Json, ct)
                   ?? throw new SwitchException("Host agent sent an empty answer.");
        }
    }

    /// <summary>
    /// Sends only through this PC's Tailscale adapter. The token and clipboard text travel as plain HTTP inside
    /// Tailscale's encrypted tunnel. Without this, a PC with Tailscale switched off could send them to whatever
    /// machine on the local network happens to use the same 100.x address.
    /// (A loopback address is used as it is, for local testing.)
    /// </summary>
    private static SocketsHttpHandler TailscaleOnlyHandler(string host) => new()
    {
        UseProxy = false,
        ConnectCallback = async (context, ct) =>
        {
            var target = context.DnsEndPoint;
            var socket = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork,
                System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp) { NoDelay = true };
            try
            {
                var isLoopback = IPAddress.TryParse(target.Host, out var ip) && IPAddress.IsLoopback(ip);
                if (!isLoopback)
                {
                    var local = TailscaleAddress.Find()
                        ?? throw new HttpRequestException("Tailscale is not connected on this PC.");
                    socket.Bind(new IPEndPoint(local, 0));
                }
                await socket.ConnectAsync(target, ct);
                return new System.Net.Sockets.NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        },
    };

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
