using System.Runtime.InteropServices;
using RemoteSwitch.Client;

// RemoteSwitch tray app.
//
//   RemoteSwitch.exe                    tray mode (single instance)
//   RemoteSwitch.exe --rdp              switch to Remote Desktop once and exit   (old name: --work)
//   RemoteSwitch.exe --moonlight [app]  switch to Moonlight once and exit        (old name: --play)
//   RemoteSwitch.exe --lock             close Moonlight, lock the host PC and exit
//   RemoteSwitch.exe --status           print the host status and exit
//   --config <path>                     use another client.json (testing)
//
// The one-shot modes are handy for desktop shortcuts and print to the console when started from one.

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        var configPath = ArgValue(args, "--config");
        var cfg = ClientConfig.Load(configPath);

        if (Has(args, "--rdp") || Has(args, "--moonlight") || Has(args, "--work") || Has(args, "--play")
            || Has(args, "--status") || Has(args, "--lock"))
            return RunOnce(args, cfg);

        using var mutex = new Mutex(true, @"Local\RemoteSwitch.Tray", out var first);
        if (!first)
        {
            MessageBox.Show("RemoteSwitch is already running — look for its icon in the tray.", "RemoteSwitch");
            return 0;
        }

        ApplicationConfiguration.Initialize();
        Application.Run(new TrayContext(cfg));
        return 0;
    }

    private static int RunOnce(string[] args, ClientConfig cfg)
    {
        var hasConsole = AttachConsole(-1);
        void Say(string msg)
        {
            ClientLog.Write(msg);
            if (hasConsole) Console.WriteLine(msg);
        }

        var switcher = new Switcher(cfg);
        var progress = new SyncProgress(Say);
        try
        {
            string result;
            if (Has(args, "--status"))
                result = Switcher.Describe(switcher.StatusAsync().GetAwaiter().GetResult());
            else if (Has(args, "--rdp") || Has(args, "--work"))
                result = switcher.RemoteDesktopAsync(progress).GetAwaiter().GetResult();
            else if (Has(args, "--lock"))
                result = switcher.LockHostAsync().GetAwaiter().GetResult();
            else
                result = switcher.MoonlightAsync(ArgValue(args, "--moonlight") ?? ArgValue(args, "--play"), progress)
                    .GetAwaiter().GetResult();

            Say(result);
            return 0;
        }
        catch (SwitchException ex)
        {
            Say("Error: " + ex.Message);
            if (!hasConsole) MessageBox.Show(ex.Message, "RemoteSwitch", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return 1;
        }
    }

    private static bool Has(string[] args, string name) =>
        args.Any(a => a.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static string? ArgValue(string[] args, string name)
    {
        var i = Array.FindIndex(args, a => a.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (i < 0 || i + 1 >= args.Length || args[i + 1].StartsWith("--")) return null;
        return args[i + 1];
    }

    private sealed class SyncProgress(Action<string> report) : IProgress<string>
    {
        public void Report(string value) => report(value);
    }

    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int processId);
}
