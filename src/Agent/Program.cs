using System.Net;
using RemoteSwitch.Agent;
using RemoteSwitch.Shared;

// RemoteSwitch home agent.
//
//   RemoteSwitch.Agent.exe                 normal mode: binds to this PC's Tailscale address only,
//                                          reads %ProgramData%\RemoteSwitch\agent.json, runs tscon for real.
//   RemoteSwitch.Agent.exe --dev           test mode: binds 127.0.0.1, uses .\agent.dev.json (created if missing),
//                                          never runs tscon (dry run).
//   --config <path>  --port <n>            optional overrides.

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

var sessions = new Sessions(log, dryRun: dev);
var guard = new AuthGuard(config.Token, log);

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
AppDomain.CurrentDomain.ProcessExit += (_, _) => stop.Cancel();

log.Info($"RemoteSwitch agent starting ({(dev ? "DEV / dry run" : "normal")}), config {configPath}");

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
        app = BuildApp(ip, config.Port, dev, sessions, guard, log);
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

static WebApplication BuildApp(IPAddress ip, int port, bool dev, Sessions sessions, AuthGuard guard, FileLog log)
{
    var builder = WebApplication.CreateBuilder(new WebApplicationOptions
    {
        ContentRootPath = AppContext.BaseDirectory,
    });
    builder.Logging.ClearProviders();
    builder.WebHost.ConfigureKestrel(o =>
    {
        o.AddServerHeader = false;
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
            return Results.Ok(sessions.GetStatus());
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
