using System.Text;
using System.Text.Json;

namespace RemoteSwitch.Agent;

/// <summary>
/// Child-process side of clipboard access. The agent (SYSTEM) starts this inside the signed-in user's session
/// as "RemoteSwitch.Agent.exe --clipboard-companion" and talks to it over stdin/stdout, one JSON object per line:
///   {"op":"seq"}               -> {"ok":true,"seq":123}
///   {"op":"get"}               -> {"ok":true,"seq":123,"text":"..."}
///   {"op":"set","text":"..."}  -> {"ok":true,"seq":124}
///   {"op":"lock"}              -> {"ok":true}   (normal Windows lock of that session)
/// It exits when stdin closes.
/// </summary>
public static class ClipboardCompanion
{
    public sealed record Request(string Op, string? Text);
    public sealed record Response(bool Ok, long Seq, string? Text, string? Error);

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static int Run()
    {
        var utf8 = new UTF8Encoding(false);
        using var input = new StreamReader(Console.OpenStandardInput(), utf8);
        using var output = new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true, NewLine = "\n" };

        // Clipboard calls are made from an STA thread, as Windows prefers.
        Response? pending = null;
        string? line;
        while ((line = input.ReadLine()) is not null)
        {
            if (line.Length == 0) continue;
            var t = new Thread(() => pending = Handle(line));
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            t.Join();
            output.WriteLine(JsonSerializer.Serialize(pending, Json));
        }
        return 0;
    }

    public static Response Handle(string line)
    {
        try
        {
            var req = JsonSerializer.Deserialize<Request>(line, Json) ?? throw new InvalidDataException("empty request");
            return req.Op switch
            {
                "seq" => new Response(true, NativeClipboard.Sequence(), null, null),
                "get" => new Response(true, NativeClipboard.Sequence(), NativeClipboard.GetText(), null),
                "set" => Set(req.Text ?? ""),
                // Normal Windows lock (like Start → Lock): the session stays where it is.
                "lock" => LockWorkStation()
                    ? new Response(true, 0, null, null)
                    : new Response(false, 0, null, $"LockWorkStation failed ({System.Runtime.InteropServices.Marshal.GetLastWin32Error()})"),
                _ => new Response(false, 0, null, $"unknown op '{req.Op}'"),
            };
        }
        catch (Exception ex)
        {
            return new Response(false, 0, null, ex.Message);
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern bool LockWorkStation();

    private static Response Set(string text)
    {
        NativeClipboard.SetText(text);
        return new Response(true, NativeClipboard.Sequence(), null, null);
    }
}
