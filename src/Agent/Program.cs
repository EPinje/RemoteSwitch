using System.Net;
using RemoteSwitch.Agent;
using RemoteSwitch.Shared;

// RemoteSwitch host agent.
//
//   RemoteSwitch.Agent.exe                 normal mode: binds to this PC's Tailscale address only,
//                                          reads %ProgramData%\RemoteSwitch\agent.json, runs tscon for real.
//   RemoteSwitch.Agent.exe --dev           test mode: binds 127.0.0.1, uses .\agent.dev.json (created if missing),
//                                          never runs tscon (dry run).
//   --config <path>  --port <n>            optional overrides.
//   RemoteSwitch.Agent.exe --clipboard-companion
//                                          internal: started by the agent inside the user's session
//                                          to read/write that user's clipboard over stdin/stdout.

if (args.Contains("--clipboard-companion", StringComparer.OrdinalIgnoreCase))
    return ClipboardCompanion.Run();

var dev = args.Contains("--dev", StringComparer.OrdinalIgnoreCase);
var configPath = ArgValue(args, "--config")
    ?? (dev ? Path.Combine(Environment.CurrentDirectory, "agent.dev.json")
            : Path.Combine(AgentConfig.DefaultDirectory, "agent.json"));
var logDir = dev
    ? Path.Combine(Environment.CurrentDirectory, "logs-dev")
    : Path.Combine(AgentConfig.DefaultDirectory, "logs");

var log = new FileLog(logDir);

AgentConfig config;
try
{
    if (dev)
    {
        config = AgentConfig.LoadOrCreateDev(configPath, out var created);
        if (created) log.Info($"[dev] Created {configPath} with a new token.");
    }
    else
    {
        config = AgentConfig.Load(configPath);
    }
}
catch (Exception ex)
{
    log.Error(ex.Message);
    return 2;
}

if (int.TryParse(ArgValue(args, "--port"), out var portOverride)) config.Port = portOverride;

var sessions = new Sessions(log, dryRun: dev, allowReattachDisconnected: config.AllowReattachDisconnected,
    allowedUser: config.AllowedUser);
var guard = new AuthGuard(config.Token, log);
// --dev-companion (testing): start the session helper as a separate process, as the installed agent does.
using var clipboard = new ClipboardHost(log, companionAsSelf: dev && args.Contains("--dev-companion", StringComparer.OrdinalIgnoreCase));
var lease = new StreamLease(log);

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
AppDomain.CurrentDomain.ProcessExit += (_, _) => stop.Cancel();

log.Info($"RemoteSwitch agent {Protocol.Version} starting ({(dev ? "DEV / dry run" : "normal")}), config {configPath}, " +
         $"reattach disconnected sessions: {(config.AllowReattachDisconnected ? "ON" : "off")}, " +
         $"return to the screen locked after Remote Desktop: {(config.ReturnToScreenLocked ? "on" : "OFF")}, " +
         $"allowed user: {(string.IsNullOrWhiteSpace(config.AllowedUser) ? "ANY (set one with install-agent.ps1 -User)" : config.AllowedUser)}");

// The host locks itself when a stream's keepalives stop without a proper end.
_ = lease.RunAsync(ct => sessions.LockAsync(clipboard, ct), stop.Token);

// A session that Remote Desktop leaves disconnected goes back to the host's own screen, locked.
if (config.ReturnToScreenLocked) _ = sessions.RunReturnLoopAsync(clipboard, stop.Token);

while (!stop.IsCancellationRequested)
{
    IPAddress? ip;
    try
    {
        ip = dev ? IPAddress.Loopback : await WaitForTailscaleAsync(log, stop.Token);
    }
    catch (OperationCanceledException)
    {
        break;
    }

    using var restart = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
    WebApplication? app = null;
    try
    {
        app = BuildApp(ip, config.Port, dev, sessions, clipboard, lease, guard, log);
        await app.StartAsync(stop.Token);
        log.Info($"Listening on http://{ip}:{config.Port}");

        if (!dev) _ = WatchAddressAsync(ip, restart, log);
        await Task.Delay(Timeout.Infinite, restart.Token);
    }
    catch (OperationCanceledException)
    {
        // stop requested, or the Tailscale address changed
    }
    catch (Exception ex)
    {
        log.Error($"Listener failed: {ex.Message}. Retrying in 15 s.");
        try { await Task.Delay(TimeSpan.FromSeconds(15), stop.Token); } catch (OperationCanceledException) { }
    }
    finally
    {
        if (app is not null)
        {
            try { await app.StopAsync(TimeSpan.FromSeconds(5)); } catch { /* ignore */ }
            await app.DisposeAsync();
        }
    }
}

log.Info("RemoteSwitch agent stopped");
return 0;

static WebApplication BuildApp(IPAddress ip, int port, bool dev, Sessions sessions, ClipboardHost clipboard, StreamLease lease,
    AuthGuard guard, FileLog log)
{
    var builder = WebApplication.CreateBuilder(new WebApplicationOptions
    {
        ContentRootPath = AppContext.BaseDirectory,
    });
    builder.Logging.ClearProviders();
    builder.WebHost.ConfigureKestrel(o =>
    {
        o.AddServerHeader = false;
        o.Limits.MaxRequestBodySize = 4 * 1024 * 1024; // clipboard text is capped at 1M chars
        o.Listen(ip, port);
    });
    builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.WriteIndented = true);

    var app = builder.Build();

    // Every request needs the bearer token. Outside dev mode, only Tailscale peers may connect at all.
    app.Use(async (ctx, next) =>
    {
        var remote = ctx.Connection.RemoteIpAddress;
        var addr = remote?.ToString() ?? "unknown";

        if (!dev && (remote is null || !TailscaleAddress.IsCgnat(remote)))
        {
            log.Warn($"Refused non-Tailscale address {addr}");
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        switch (guard.Check(addr, ctx.Request.Headers.Authorization))
        {
            case AuthGuard.Result.Ok:
                await next();
                break;
            case AuthGuard.Result.LockedOut:
                ctx.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                break;
            default:
                ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                break;
        }
    });

    app.MapGet(Protocol.StatusPath, () =>
    {
        try
        {
            return Results.Ok(sessions.GetStatus() with { StreamLeaseActive = lease.Active });
        }
        catch (Exception ex)
        {
            log.Error($"status failed: {ex.Message}");
            return Results.Problem(ex.Message);
        }
    });

    app.MapPost(Protocol.ToConsolePath, async (HttpContext ctx) =>
    {
        try
        {
            log.Info($"to-console requested by {ctx.Connection.RemoteIpAddress}");
            return Results.Ok(await sessions.MoveToConsoleAsync(ctx.RequestAborted));
        }
        catch (Exception ex)
        {
            log.Error($"to-console failed: {ex.Message}");
            return Results.Problem(ex.Message);
        }
    });

    app.MapPost(Protocol.PrepareToConsolePath, async (HttpContext ctx) =>
    {
        try
        {
            return Results.Ok(await sessions.PrepareMoveAsync(ctx.RequestAborted));
        }
        catch (Exception ex)
        {
            log.Error($"prepare failed: {ex.Message}");
            return Results.Problem(ex.Message);
        }
    });

    app.MapPost(Protocol.LockPath, async (HttpContext ctx) =>
    {
        try
        {
            log.Info($"lock requested by {ctx.Connection.RemoteIpAddress}");
            lease.End("lock requested");
            return Results.Ok(await sessions.LockAsync(clipboard, ctx.RequestAborted));
        }
        catch (Exception ex)
        {
            log.Error($"lock failed: {ex.Message}");
            return Results.Problem(ex.Message);
        }
    });

    app.MapPost(Protocol.StreamKeepAlivePath, () =>
    {
        lease.Touch();
        return Results.Ok(new LeaseDto(true, Protocol.LeaseSeconds));
    });

    app.MapPost(Protocol.StreamEndPath, () =>
    {
        lease.End("ended by the tray app");
        return Results.Ok(new LeaseDto(false, 0));
    });

    // The clipboard is only shared for the allowed user (when one is set).
    IResult? ClipboardRefusal() =>
        sessions.ConsoleUserRefusal() is { } why
            ? Results.Problem(why, statusCode: StatusCodes.Status503ServiceUnavailable)
            : null;

    app.MapGet(Protocol.ClipboardSeqPath, async (HttpContext ctx) =>
    {
        try
        {
            if (ClipboardRefusal() is { } refused) return refused;
            return Results.Ok(new ClipboardDto(await clipboard.SeqAsync(ctx.RequestAborted), null));
        }
        catch (Exception ex)
        {
            return Results.Problem(ex.Message, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    });

    app.MapGet(Protocol.ClipboardPath, async (HttpContext ctx) =>
    {
        try
        {
            if (ClipboardRefusal() is { } refused) return refused;
            return Results.Ok(await clipboard.GetAsync(ctx.RequestAborted));
        }
        catch (Exception ex)
        {
            return Results.Problem(ex.Message, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    });

    app.MapPut(Protocol.ClipboardPath, async (HttpContext ctx, ClipboardSetDto body) =>
    {
        if (body.Text is null) return Results.BadRequest();
        if (body.Text.Length > Protocol.MaxClipboardChars)
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        try
        {
            if (ClipboardRefusal() is { } refused) return refused;
            var seq = await clipboard.SetAsync(body.Text, ctx.RequestAborted);
            log.Info($"clipboard set from {ctx.Connection.RemoteIpAddress} ({body.Text.Length} chars)");
            return Results.Ok(new ClipboardDto(seq, null));
        }
        catch (Exception ex)
        {
            return Results.Problem(ex.Message, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    });

    return app;
}

static async Task<IPAddress> WaitForTailscaleAsync(FileLog log, CancellationToken ct)
{
    var warned = false;
    while (true)
    {
        var ip = TailscaleAddress.Find();
        if (ip is not null) return ip;

        if (!warned)
        {
            log.Warn("No Tailscale address yet. Waiting (checking every 10 s).");
            warned = true;
        }
        await Task.Delay(TimeSpan.FromSeconds(10), ct);
    }
}

static async Task WatchAddressAsync(IPAddress current, CancellationTokenSource restart, FileLog log)
{
    try
    {
        while (!restart.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(30), restart.Token);
            var now = TailscaleAddress.Find();
            if (now is null || !now.Equals(current))
            {
                log.Warn($"Tailscale address changed ({current} -> {now?.ToString() ?? "none"}). Rebinding.");
                restart.Cancel();
                return;
            }
        }
    }
    catch (OperationCanceledException)
    {
        // normal shutdown
    }
}

static string? ArgValue(string[] args, string name)
{
    var i = Array.FindIndex(args, a => a.Equals(name, StringComparison.OrdinalIgnoreCase));
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}
