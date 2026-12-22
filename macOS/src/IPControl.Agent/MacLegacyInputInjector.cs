using System.Diagnostics;
using IPControl.Shared;

namespace IPControl.Agent;

internal sealed class MacLegacyInputInjector : IInputInjector
{
    private static readonly Lazy<string> PythonExecutable = new(ResolvePythonExecutable);
    private int _x = 400;
    private int _y = 300;

    public string Name => "macOS AppleScript/Quartz (legacy)";

    public Task<bool> ProbeAsync()
    {
        try
        {
            return Task.FromResult(File.Exists(PythonExecutable.Value)
                && File.Exists("/usr/bin/osascript")
                && CanImportQuartz(PythonExecutable.Value));
        }
        catch { return Task.FromResult(false); }
    }

    public async Task ApplyAsync(InputPacket packet)
    {
        switch (packet.Kind)
        {
            case InputPacketKind.MouseMove:
                if (packet.IsAbsolute)
                {
                    _x = (int)Math.Round(packet.X);
                    _y = (int)Math.Round(packet.Y);
                }
                else
                {
                    _x += packet.DeltaX; _y += packet.DeltaY;
                }
                await RunPythonQuartzAsync($"move({_x}, {_y})");
                break;
            case InputPacketKind.MouseButton:
                await RunPythonQuartzAsync(packet.IsDown ? $"mouse_down({_x}, {_y})" : $"mouse_up({_x}, {_y})");
                break;
            case InputPacketKind.MouseWheel:
                await RunPythonQuartzAsync($"scroll({packet.WheelDelta})");
                break;
            case InputPacketKind.Key:
                if (packet.IsDown)
                    await RunAppleScriptAsync($"tell application \"System Events\" to key code {MapWindowsVkToMacKeyCode(packet.KeyCode)}");
                break;
            case InputPacketKind.Clipboard:
                await RunPbcopyAsync(packet.ClipboardText);
                break;
        }
    }

    private static int MapWindowsVkToMacKeyCode(int vk) => vk switch
    {
        // Letters A-Z
        >= 0x41 and <= 0x5A => "ABCDEFGHIJKLMNOPQRSTUVWXYZ".IndexOf((char)vk) switch
        {
            0 => 0, 1 => 11, 2 => 8, 3 => 2, 4 => 14, 5 => 3, 6 => 5, 7 => 4, 8 => 34, 9 => 38,
            10 => 40, 11 => 37, 12 => 46, 13 => 45, 14 => 31, 15 => 35, 16 => 12, 17 => 15, 18 => 1, 19 => 17,
            20 => 32, 21 => 9, 22 => 13, 23 => 7, 24 => 16, 25 => 6, _ => 0
        },
        // Numbers 0-9 (top row)
        0x30 => 29, 0x31 => 18, 0x32 => 19, 0x33 => 20, 0x34 => 21,
        0x35 => 23, 0x36 => 22, 0x37 => 26, 0x38 => 28, 0x39 => 25,
        // Special keys
        0x20 => 49, 0x0D => 36, 0x08 => 51, 0x1B => 53, 0x09 => 48,
        0x14 => 57,
        0x25 => 123, 0x27 => 124, 0x26 => 126, 0x28 => 125,
        0x21 => 116, 0x22 => 121, 0x24 => 115, 0x23 => 119, 0x2D => 114, 0x2E => 117,
        0x90 => 71, 0x91 => 107,
        // Common punctuation
        0xBD => 27, 0xBB => 24, 0xDB => 33, 0xDD => 30,
        0xBA => 41, 0xDE => 39, 0xBC => 43, 0xBE => 47, 0xBF => 44,
        0xDC => 42, 0xC0 => 50,
        _ => 49
    };

    private static Task RunAppleScriptAsync(string script) => RunProcessAsync("/usr/bin/osascript", ["-e", script]);

    private static Task RunPbcopyAsync(string text) => string.IsNullOrEmpty(text)
        ? Task.CompletedTask
        : RunProcessWithInputAsync("/usr/bin/pbcopy", [], text);

    private static Task RunPythonQuartzAsync(string call)
    {
        string script = $$"""
try:
    from Quartz import CGEventCreateMouseEvent, CGEventPost, CGEventCreateScrollWheelEvent, kCGHIDEventTap, kCGEventMouseMoved, kCGEventLeftMouseDown, kCGEventLeftMouseUp, kCGMouseButtonLeft
    def move(x, y):
        CGEventPost(kCGHIDEventTap, CGEventCreateMouseEvent(None, kCGEventMouseMoved, (x, y), kCGMouseButtonLeft))
    def mouse_down(x, y):
        CGEventPost(kCGHIDEventTap, CGEventCreateMouseEvent(None, kCGEventLeftMouseDown, (x, y), kCGMouseButtonLeft))
    def mouse_up(x, y):
        CGEventPost(kCGHIDEventTap, CGEventCreateMouseEvent(None, kCGEventLeftMouseUp, (x, y), kCGMouseButtonLeft))
    def scroll(delta):
        CGEventPost(kCGHIDEventTap, CGEventCreateScrollWheelEvent(None, 0, 1, int(delta / 120)))
    {{call}}
except Exception as exc:
    print(exc)
""";
        return RunProcessAsync(PythonExecutable.Value, ["-c", script]);
    }

    private static string ResolvePythonExecutable()
    {
        string? configured = Environment.GetEnvironmentVariable("IPCONTROL_PYTHON");
        string[] candidates = string.IsNullOrWhiteSpace(configured)
            ? ["/Library/Frameworks/Python.framework/Versions/3.10/bin/python3", "/usr/local/bin/python3", "/usr/bin/python3"]
            : [configured, "/Library/Frameworks/Python.framework/Versions/3.10/bin/python3", "/usr/local/bin/python3", "/usr/bin/python3"];
        foreach (string c in candidates.Distinct())
        {
            if (!File.Exists(c)) continue;
            if (CanImportQuartz(c)) return c;
        }
        return "/usr/bin/python3";
    }

    private static bool CanImportQuartz(string python)
    {
        try
        {
            ProcessStartInfo si = new(python) { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false };
            si.ArgumentList.Add("-c"); si.ArgumentList.Add("import Quartz");
            using Process? p = Process.Start(si);
            return p is not null && p.WaitForExit(5_000) && p.ExitCode == 0;
        }
        catch { return false; }
    }

    private static async Task RunProcessAsync(string fileName, IReadOnlyList<string> args)
    {
        ProcessStartInfo si = new(fileName) { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false };
        foreach (string a in args) si.ArgumentList.Add(a);
        using Process? p = Process.Start(si);
        if (p is null) return;
        await p.WaitForExitAsync();
        string err = await p.StandardError.ReadToEndAsync();
        if (!string.IsNullOrWhiteSpace(err)) Console.WriteLine(err.Trim());
    }

    private static async Task RunProcessWithInputAsync(string fileName, IReadOnlyList<string> args, string input)
    {
        ProcessStartInfo si = new(fileName) { RedirectStandardError = true, RedirectStandardOutput = true, RedirectStandardInput = true, UseShellExecute = false };
        foreach (string a in args) si.ArgumentList.Add(a);
        using Process? p = Process.Start(si);
        if (p is null) return;
        await p.StandardInput.WriteAsync(input);
        p.StandardInput.Close();
        await p.WaitForExitAsync();
        string err = await p.StandardError.ReadToEndAsync();
        if (!string.IsNullOrWhiteSpace(err)) Console.WriteLine(err.Trim());
    }
}
