using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;

/// <summary>Run by .NET as the host starts, before its Main, when DOTNET_STARTUP_HOOKS names this assembly (MacDriver
/// sets it). The runtime looks for this name, in no namespace.</summary>
static class StartupHook
{
    public static void Initialize()
    {
        if (Environment.GetEnvironmentVariable(StandaloneTests.MacAgent.PipeVariable) is { Length: > 0 } pipe)
            StandaloneTests.MacAgent.Start(pipe);
    }
}

namespace StandaloneTests
{
    /// <summary>
    /// The part of <see cref="MacDriver"/> in the host's process: does what it asks, on the main thread, where Cocoa has to
    /// be called. Input is events put into the application's own queue, so it goes the way real input does from there.
    /// Sizes and positions are in pixels, from the top left.
    /// </summary>
    static unsafe class MacAgent
    {
        public const string PipeVariable = "STANDALONE_TESTS_PIPE";

        // NSEventType
        public const int MouseDown = 1, MouseUp = 2, MouseMoved = 5, MouseDragged = 6;
        const int KeyDown = 10, KeyUp = 11;

        const ushort KeyCodeF11 = 103;
        const string CharactersF11 = "\uF70E"; // NSF11FunctionKey
        const nuint ModifierFunction = 1 << 23;

        static string command = "", answer = "";
        static readonly AutoResetEvent done = new(false);

        public static void Start(string pipeName)
        {
            new Thread(() => Run(pipeName)) { IsBackground = true, Name = "Test agent" }.Start();
        }

        static void Run(string pipeName)
        {
            try
            {
                using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut);

                pipe.Connect(10000);

                using var reader = new StreamReader(pipe, leaveOpen: true);
                using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };

                nint mainQueue = NativeLibrary.GetExport(NativeLibrary.Load(LibSystem), "_dispatch_main_q");

                while (reader.ReadLine() is string line)
                {
                    command = line;

                    dispatch_async_f(mainQueue, 0, &OnMainThread);

                    // Not answered: the main thread is stuck, and a later answer would be taken for another command's
                    if (!done.WaitOne(20000))
                    {
                        writer.WriteLine("error: the main thread didn't answer");

                        return;
                    }

                    writer.WriteLine(answer);
                }
            }
            catch (Exception e) when (e is IOException or TimeoutException)
            {
                // The test ended first
                Console.Error.WriteLine("Test agent: " + e.Message);
            }
        }

        [UnmanagedCallersOnly]
        static void OnMainThread(nint context)
        {
            nint pool = objc_autoreleasePoolPush();

            try
            {
                answer = Do(command);
            }
            catch (Exception e)
            {
                answer = "error: " + e.Message;
            }

            objc_autoreleasePoolPop(pool);

            done.Set();
        }

        static string Do(string line)
        {
            string[] parts = line.Split(' ', 2);

            if (parts[0] == "find") return Find(parts[1]).ToString();

            long[] numbers = parts[1].Split(' ').Select(p => long.Parse(p, CultureInfo.InvariantCulture)).ToArray();
            nint view = (nint)numbers[0];
            nint window = Send(view, "window");

            double scale = window != 0 ? SendDouble(window, "backingScaleFactor") : 1;

            string Pixels(CGRect rect) => $"{Pixel(rect.Width)}x{Pixel(rect.Height)}";
            int Pixel(double points) => (int)Math.Round(points * scale);

            switch (parts[0])
            {
                case "children":
                    return string.Join(' ', Items(Send(view, "subviews")));

                case "parent":
                    return Send(view, "superview").ToString();

                case "position":
                    CGRect frame = SendRect(view, "frame"); // from the top: UILayout's views are flipped

                    return $"{Pixel(frame.X)} {Pixel(frame.Y)}";

                case "size":
                    return Pixels(SendRect(view, "bounds"));

                case "scale":
                    return scale.ToString(CultureInfo.InvariantCulture);

                case "screen":
                    return Pixels(SendRect(Send(window, "screen"), "frame"));

                case "toplevel":
                    return (window != 0) && (Send(window, "contentView") == view) ? "1" : "0";

                case "resize":
                    SendSize(window, Sel("setContentSize:"), new CGPoint { X = numbers[1] / scale, Y = numbers[2] / scale });

                    return "ok";

                case "close":
                    SendVoid(window, Sel("performClose:"), 0);

                    return "ok";

                case "mouse":
                    CGPoint location = Convert(view, Sel("convertPoint:toView:"),
                        new CGPoint { X = numbers[2] / scale, Y = numbers[3] / scale }, 0);

                    Post(MouseEvent(Class("NSEvent"),
                        Sel("mouseEventWithType:location:modifierFlags:timestamp:windowNumber:context:eventNumber:clickCount:pressure:"),
                        (nuint)numbers[1], location, 0, 0, Send(window, "windowNumber"), 0, 0, 1, 1));

                    return "ok";

                case "f11":
                    nint characters = Text(CharactersF11);

                    Post(KeyEvent(Class("NSEvent"),
                        Sel("keyEventWithType:location:modifierFlags:timestamp:windowNumber:context:characters:charactersIgnoringModifiers:isARepeat:keyCode:"),
                        (nuint)(numbers[1] != 0 ? KeyDown : KeyUp), default, ModifierFunction, 0, Send(window, "windowNumber"), 0,
                        characters, characters, 0, KeyCodeF11));

                    return "ok";

                default:
                    return "error: unknown command";
            }
        }

        // The content view of the visible window with this title, or 0.
        static nint Find(string title)
        {
            foreach (nint window in Items(Send(App, "windows")))
            {
                if ((SendBool(window, Sel("isVisible")) != 0) &&
                    (Marshal.PtrToStringUTF8(Send(Send(window, "title"), "UTF8String")) == title))
                    return Send(window, "contentView");
            }

            return 0;
        }

        static nint[] Items(nint array)
        {
            var items = new nint[(int)Send(array, "count")];

            for (int i = 0; i < items.Length; i++) items[i] = SendIndex(array, Sel("objectAtIndex:"), (nuint)i);

            return items;
        }

        static nint App => Send(Class("NSApplication"), "sharedApplication");

        static void Post(nint e) => SendPost(App, Sel("postEvent:atStart:"), e, 0);

        static nint Text(string text) => SendText(Class("NSString"), Sel("stringWithUTF8String:"), text);

        static nint Class(string name) => objc_getClass(name);

        static nint Sel(string name) => sel_registerName(name);

        static nint Send(nint self, string selector) => Send(self, Sel(selector));

        static double SendDouble(nint self, string selector) => SendDouble(self, Sel(selector));

        // A struct this big comes back in registers on arm64, but on x64 through a function of its own
        static CGRect SendRect(nint self, string selector)
        {
            if (RuntimeInformation.ProcessArchitecture == Architecture.Arm64) return SendRect(self, Sel(selector));

            SendRectX64(out CGRect rect, self, Sel(selector));

            return rect;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct CGPoint
        {
            public double X, Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct CGRect
        {
            public double X, Y, Width, Height;
        }

        const string ObjC = "/usr/lib/libobjc.A.dylib";
        const string LibSystem = "/usr/lib/libSystem.B.dylib";
        const string Message = "objc_msgSend";

        [DllImport(LibSystem)] static extern void dispatch_async_f(nint queue, nint context, delegate* unmanaged<nint, void> work);
        [DllImport(ObjC)] static extern nint objc_getClass([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
        [DllImport(ObjC)] static extern nint sel_registerName([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
        [DllImport(ObjC)] static extern nint objc_autoreleasePoolPush();
        [DllImport(ObjC)] static extern void objc_autoreleasePoolPop(nint pool);
        [DllImport(ObjC, EntryPoint = Message)] static extern nint Send(nint self, nint selector);
        [DllImport(ObjC, EntryPoint = Message)] static extern void SendVoid(nint self, nint selector, nint a);
        [DllImport(ObjC, EntryPoint = Message)] static extern void SendPost(nint self, nint selector, nint a, byte b);
        [DllImport(ObjC, EntryPoint = Message)] static extern nint SendIndex(nint self, nint selector, nuint a);
        [DllImport(ObjC, EntryPoint = Message)] static extern nint SendText(nint self, nint selector, [MarshalAs(UnmanagedType.LPUTF8Str)] string a);
        [DllImport(ObjC, EntryPoint = Message)] static extern byte SendBool(nint self, nint selector);
        [DllImport(ObjC, EntryPoint = Message)] static extern double SendDouble(nint self, nint selector);
        [DllImport(ObjC, EntryPoint = Message)] static extern CGRect SendRect(nint self, nint selector);
        [DllImport(ObjC, EntryPoint = "objc_msgSend_stret")] static extern void SendRectX64(out CGRect rect, nint self, nint selector);
        [DllImport(ObjC, EntryPoint = Message)] static extern void SendSize(nint self, nint selector, CGPoint size);
        [DllImport(ObjC, EntryPoint = Message)] static extern CGPoint Convert(nint self, nint selector, CGPoint a, nint b);
        [DllImport(ObjC, EntryPoint = Message)]
        static extern nint MouseEvent(nint self, nint selector, nuint type, CGPoint location, nuint flags, double timestamp,
            nint windowNumber, nint context, nint eventNumber, nint clickCount, float pressure);
        [DllImport(ObjC, EntryPoint = Message)]
        static extern nint KeyEvent(nint self, nint selector, nuint type, CGPoint location, nuint flags, double timestamp,
            nint windowNumber, nint context, nint characters, nint charactersIgnoringModifiers, byte isRepeat, ushort keyCode);
    }
}
