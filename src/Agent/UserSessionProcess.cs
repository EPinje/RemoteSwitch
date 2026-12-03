using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using RemoteSwitch.Shared;

namespace RemoteSwitch.Agent;

/// <summary>
/// Actions that must run inside the session of the user signed in on the console: the clipboard and the
/// normal Windows lock. Running as SYSTEM, it keeps a companion process ("--clipboard-companion") alive
/// inside that user's session and talks to it over pipes. When not running as SYSTEM (dev mode), clipboard
/// calls use this process's own clipboard, and locking is refused.
/// </summary>
public sealed class ClipboardHost : IDisposable
{
    private readonly FileLog _log;
    private readonly bool _useCompanion;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private Process? _child;
    private int _childSession = -1;
    private StreamWriter? _toChild;
    private StreamReader? _fromChild;

    private readonly bool _ownToken;

    /// <param name="companionAsSelf">Testing only: run the companion as the current user instead of in-process.</param>
    public ClipboardHost(FileLog log, bool companionAsSelf = false)
    {
        _log = log;
        using var me = WindowsIdentity.GetCurrent();
        _ownToken = companionAsSelf && !me.IsSystem;
        _useCompanion = me.IsSystem || _ownToken;
    }

    public async Task<long> SeqAsync(CancellationToken ct) =>
        (await SendAsync(new ClipboardCompanion.Request("seq", null), ct)).Seq;

    public async Task<ClipboardDto> GetAsync(CancellationToken ct)
    {
        var r = await SendAsync(new ClipboardCompanion.Request("get", null), ct);
        return new ClipboardDto(r.Seq, r.Text);
    }

    public async Task<long> SetAsync(string text, CancellationToken ct) =>
        (await SendAsync(new ClipboardCompanion.Request("set", text), ct)).Seq;

    /// <summary>Normal Windows lock of the console user's session (like Start → Lock).</summary>
    public async Task LockWorkstationAsync(CancellationToken ct)
    {
        if (!_useCompanion)
            throw new InvalidOperationException("Locking needs the agent to run as SYSTEM.");
        await SendAsync(new ClipboardCompanion.Request("lock", null), ct);
    }

    private async Task<ClipboardCompanion.Response> SendAsync(ClipboardCompanion.Request req, CancellationToken ct)
    {
        var line = JsonSerializer.Serialize(req, ClipboardCompanion.Json);

        ClipboardCompanion.Response resp;
        if (!_useCompanion)
        {
            // Dev mode: same user, same session. Use an STA thread like the companion does.
            ClipboardCompanion.Response? r = null;
            var t = new Thread(() => r = ClipboardCompanion.Handle(line));
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            await Task.Run(t.Join, ct);
            resp = r!;
        }
        else
        {
            await _gate.WaitAsync(ct);
            try
            {
                resp = await SendToCompanionAsync(line, ct);
            }
            finally
            {
                _gate.Release();
            }
        }

        if (!resp.Ok) throw new InvalidOperationException($"{(req.Op == "lock" ? "Lock" : "Clipboard")}: {resp.Error}");
        return resp;
    }

    private async Task<ClipboardCompanion.Response> SendToCompanionAsync(string line, CancellationToken ct)
    {
        EnsureCompanion();
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            await _toChild!.WriteLineAsync(line.AsMemory(), timeout.Token);
            var answer = await _fromChild!.ReadLineAsync(timeout.Token)
                         ?? throw new IOException("companion closed its output");
            return JsonSerializer.Deserialize<ClipboardCompanion.Response>(answer, ClipboardCompanion.Json)
                   ?? throw new IOException("empty companion answer");
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or JsonException)
        {
            _log.Warn($"Clipboard companion failed ({ex.Message}); it will be restarted on the next request.");
            StopCompanion();
            throw new InvalidOperationException("Clipboard companion did not answer.");
        }
    }

    private void EnsureCompanion()
    {
        var session = (int)WTSGetActiveConsoleSessionId();
        if (_child is { HasExited: false } && _childSession == session) return;

        StopCompanion();
        StartCompanion(session);
    }

    private void StartCompanion(int session)
    {
        IntPtr userToken;
        if (_ownToken)
        {
            // Testing only: the current user's own token.
            using var me = WindowsIdentity.GetCurrent();
            if (!DuplicateTokenEx(me.Token, MAXIMUM_ALLOWED, IntPtr.Zero, SecurityImpersonation, TokenPrimary, out userToken))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "DuplicateTokenEx (own token) failed");
        }
        else if (!WTSQueryUserToken(session, out userToken))
        {
            throw new InvalidOperationException("Nobody is signed in on the host PC's screen.");
        }

        using var userTokenHandle = new SafeAccessTokenHandle(userToken);
        if (!DuplicateTokenEx(userToken, MAXIMUM_ALLOWED, IntPtr.Zero, SecurityImpersonation, TokenPrimary, out var primary))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "DuplicateTokenEx failed");
        using var primaryHandle = new SafeAccessTokenHandle(primary);

        if (!CreateEnvironmentBlock(out var env, primary, false)) env = IntPtr.Zero;

        var toChild = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
        var fromChild = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        var desktop = Marshal.StringToHGlobalUni(@"winsta0\default");
        try
        {
            var exe = Environment.ProcessPath ?? throw new InvalidOperationException("Unknown exe path");
            var stdin = toChild.ClientSafePipeHandle.DangerousGetHandle();
            var stdout = fromChild.ClientSafePipeHandle.DangerousGetHandle();

            // The companion runs with the user's rights, while this agent runs as SYSTEM. Pass it exactly the
            // two pipe handles and nothing else this process happens to have open. If the restricted start
            // fails on some Windows build, fall back to the plain start so lock and clipboard keep working.
            PROCESS_INFORMATION pi;
            if (!TryCreate(primary, exe, env, desktop, stdin, stdout, restrictHandles: true, out pi, out var err))
            {
                _log.Warn($"Restricted companion start failed (error {err}); starting it the plain way.");
                if (!TryCreate(primary, exe, env, desktop, stdin, stdout, restrictHandles: false, out pi, out err))
                    throw new Win32Exception(err, "CreateProcessAsUser failed");
            }

            CloseHandle(pi.hThread);
            CloseHandle(pi.hProcess);

            toChild.DisposeLocalCopyOfClientHandle();
            fromChild.DisposeLocalCopyOfClientHandle();

            _child = Process.GetProcessById(pi.dwProcessId);
            _childSession = session;
            _toChild = new StreamWriter(toChild, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
            _fromChild = new StreamReader(fromChild, new UTF8Encoding(false));
            _log.Info($"Clipboard companion started in session {session} (pid {pi.dwProcessId})");
        }
        catch
        {
            toChild.Dispose();
            fromChild.Dispose();
            throw;
        }
        finally
        {
            Marshal.FreeHGlobal(desktop);
            if (env != IntPtr.Zero) DestroyEnvironmentBlock(env);
        }
    }

    private static bool TryCreate(IntPtr token, string exe, IntPtr env, IntPtr desktop, IntPtr stdin, IntPtr stdout,
        bool restrictHandles, out PROCESS_INFORMATION pi, out int error)
    {
        error = 0;
        var six = new STARTUPINFOEX();
        six.StartupInfo.cb = restrictHandles ? Marshal.SizeOf<STARTUPINFOEX>() : Marshal.SizeOf<STARTUPINFO>();
        six.StartupInfo.lpDesktop = desktop;
        six.StartupInfo.dwFlags = STARTF_USESTDHANDLES | STARTF_USESHOWWINDOW;
        six.StartupInfo.wShowWindow = 0; // SW_HIDE
        six.StartupInfo.hStdInput = stdin;
        six.StartupInfo.hStdOutput = stdout;
        six.StartupInfo.hStdError = stdout;

        var flags = CREATE_UNICODE_ENVIRONMENT | CREATE_NO_WINDOW;
        var attrList = IntPtr.Zero;
        var handleList = IntPtr.Zero;
        var attrInitialized = false;
        try
        {
            if (restrictHandles)
            {
                var size = IntPtr.Zero;
                InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size); // asks for the size
                attrList = Marshal.AllocHGlobal(size);
                if (!InitializeProcThreadAttributeList(attrList, 1, 0, ref size))
                {
                    error = Marshal.GetLastWin32Error();
                    pi = default;
                    return false;
                }
                attrInitialized = true;

                handleList = Marshal.AllocHGlobal(IntPtr.Size * 2);
                Marshal.WriteIntPtr(handleList, 0, stdin);
                Marshal.WriteIntPtr(handleList, IntPtr.Size, stdout);
                if (!UpdateProcThreadAttribute(attrList, 0, (IntPtr)PROC_THREAD_ATTRIBUTE_HANDLE_LIST,
                        handleList, (IntPtr)(IntPtr.Size * 2), IntPtr.Zero, IntPtr.Zero))
                {
                    error = Marshal.GetLastWin32Error();
                    pi = default;
                    return false;
                }
                six.lpAttributeList = attrList;
                flags |= EXTENDED_STARTUPINFO_PRESENT;
            }

            var cmd = new StringBuilder($"\"{exe}\" --clipboard-companion");
            var ok = CreateProcessAsUser(token, exe, cmd, IntPtr.Zero, IntPtr.Zero, true, flags, env,
                Path.GetDirectoryName(exe), ref six, out pi);
            if (!ok) error = Marshal.GetLastWin32Error();
            return ok;
        }
        finally
        {
            if (attrInitialized) DeleteProcThreadAttributeList(attrList);
            if (attrList != IntPtr.Zero) Marshal.FreeHGlobal(attrList);
            if (handleList != IntPtr.Zero) Marshal.FreeHGlobal(handleList);
        }
    }

    private void StopCompanion()
    {
        try { _toChild?.Dispose(); } catch { /* ignore */ }
        try { _fromChild?.Dispose(); } catch { /* ignore */ }
        try
        {
            if (_child is { HasExited: false }) _child.Kill();
        }
        catch { /* ignore */ }
        _child?.Dispose();
        _child = null;
        _toChild = null;
        _fromChild = null;
        _childSession = -1;
    }

    public void Dispose() => StopCompanion();

    // ---- P/Invoke ----

    private const uint MAXIMUM_ALLOWED = 0x02000000;
    private const int SecurityImpersonation = 2;
    private const int TokenPrimary = 1;
    private const int STARTF_USESHOWWINDOW = 0x00000001;
    private const int STARTF_USESTDHANDLES = 0x00000100;
    private const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
    private const uint CREATE_NO_WINDOW = 0x08000000;

    private const uint EXTENDED_STARTUPINFO_PRESENT = 0x00080000;
    private const int PROC_THREAD_ATTRIBUTE_HANDLE_LIST = 0x00020002;

    [StructLayout(LayoutKind.Sequential)]
    private struct STARTUPINFOEX
    {
        public STARTUPINFO StartupInfo;
        public IntPtr lpAttributeList;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attribute, IntPtr value,
        IntPtr size, IntPtr previous, IntPtr returnSize);

    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(IntPtr list);

    [StructLayout(LayoutKind.Sequential)]
    private struct STARTUPINFO
    {
        public int cb;
        public IntPtr lpReserved;
        public IntPtr lpDesktop;
        public IntPtr lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess, hThread;
        public int dwProcessId, dwThreadId;
    }

    [DllImport("kernel32.dll")] private static extern uint WTSGetActiveConsoleSessionId();
    [DllImport("wtsapi32.dll", SetLastError = true)] private static extern bool WTSQueryUserToken(int sessionId, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool DuplicateTokenEx(IntPtr existing, uint access, IntPtr attributes, int impersonation, int type, out IntPtr newToken);

    [DllImport("userenv.dll", SetLastError = true)] private static extern bool CreateEnvironmentBlock(out IntPtr env, IntPtr token, bool inherit);
    [DllImport("userenv.dll", SetLastError = true)] private static extern bool DestroyEnvironmentBlock(IntPtr env);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessAsUser(IntPtr token, string app, StringBuilder cmd, IntPtr procAttr, IntPtr threadAttr,
        bool inherit, uint flags, IntPtr env, string? cwd, ref STARTUPINFOEX si, out PROCESS_INFORMATION pi);

    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
}
