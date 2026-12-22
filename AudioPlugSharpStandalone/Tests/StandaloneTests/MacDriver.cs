using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;

namespace StandaloneTests;

/// <summary>
/// macOS: another process's views can't be reached from outside, so part of this driver (<see cref="MacAgent"/>) runs
/// in the host's process, started there by .NET's startup hook. Each call here is a line sent to it, and one back.
/// A window is a view's address in the host.
/// </summary>
class MacDriver : WindowDriver
{
    NamedPipeServerStream? pipe;
    StreamReader? reader;
    StreamWriter? writer;
    bool connected;

    public override void Prepare(ProcessStartInfo start)
    {
        pipe?.Dispose();

        string name = "aps-" + Guid.NewGuid().ToString("N")[..12];

        pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        connected = false;

        start.Environment["DOTNET_STARTUP_HOOKS"] = typeof(MacDriver).Assembly.Location;
        start.Environment[MacAgent.PipeVariable] = name;
    }

    // The answer, or "" once the host is gone.
    string Ask(FormattableString command)
    {
        if (pipe == null) throw new InvalidOperationException("Prepare wasn't called");

        try
        {
            if (!connected)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));

                pipe.WaitForConnectionAsync(timeout.Token).GetAwaiter().GetResult();

                reader = new StreamReader(pipe, leaveOpen: true);
                writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
                connected = true;
            }

            writer!.WriteLine(FormattableString.Invariant(command));

            string answer = reader!.ReadLine() ?? "";

            if (!answer.StartsWith("error")) return answer;

            Console.WriteLine($"        {command}: {answer}");
        }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
            Console.WriteLine($"        {command}: {e.Message}");
        }

        return "";
    }

    static nint Handle(string answer) => nint.TryParse(answer, out nint handle) ? handle : 0;

    protected override nint FindTopLevel(string title) => Handle(Ask($"find {title}"));

    public override nint[] Children(nint window) =>
        Ask($"children {window}").Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(Handle).ToArray();

    public override (int X, int Y) Position(nint window)
    {
        string[] parts = Ask($"position {window}").Split(' ');

        return parts.Length == 2 ? (int.Parse(parts[0]), int.Parse(parts[1])) : (-1, -1);
    }

    public override string Size(nint window) => Ask($"size {window}") is { Length: > 0 } size ? size : "0x0";

    public override double Scale(nint window) =>
        double.TryParse(Ask($"scale {window}"), NumberStyles.Float, CultureInfo.InvariantCulture, out double scale) ? scale : 1;

    public override string ScreenSize(nint window) => Ask($"screen {window}");

    public override void SetClientSize(nint top, int width, int height) => Ask($"resize {top} {width} {height}");

    public override void Key(nint window, uint virtualKey)
    {
        if (virtualKey != 0x7A) throw new NotSupportedException($"key {virtualKey:X}");

        Ask($"f11 {window} 1");
        Thread.Sleep(50);

        Ask($"f11 {window} 0");
        Thread.Sleep(50);
    }

    public override void MouseMove(nint window, int x, int y, bool buttonHeld)
    {
        Ask($"mouse {window} {(buttonHeld ? MacAgent.MouseDragged : MacAgent.MouseMoved)} {x} {y}");
        Thread.Sleep(60);
    }

    public override void MouseButton(nint window, int x, int y, bool down)
    {
        Ask($"mouse {window} {(down ? MacAgent.MouseDown : MacAgent.MouseUp)} {x} {y}");
        Thread.Sleep(100);
    }

    public override bool IsTopLevel(nint window) => Ask($"toplevel {window}") == "1";

    public override bool IsChildOf(nint window, nint parent) => Handle(Ask($"parent {window}")) == parent;

    public override void Close(nint top) => Ask($"close {top}");

    // The whole screen, by the system's own tool: what's really shown, OpenGL's part of it too.
    public override void Capture(nint window, string path)
    {
        using Process? capture = Process.Start("/usr/sbin/screencapture", ["-x", Path.ChangeExtension(path, ".png")]);

        capture?.WaitForExit(10000);
    }
}
