using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Windows.Forms;
using Annex.Platform;

namespace Annex.Core
{
    // Only a hidden pointer confined to a point establishes a camera lock.
    // Hiding the cursor while typing or playing a video must never move the host mouse.
    sealed class CursorTracker
    {
        bool locked;
        int unpinnedSamples;

        public string Update(bool visible, bool pinned, Point position, Size desktop)
        {
            if (!visible && pinned && !locked) {
                locked = true;
                return "lock";
            }
            if (!locked) return null;
            // ShowCursor and ClipCursor need not change in the same sample.
            if (!visible && pinned) { unpinnedSamples = 0; return null; }
            if (!visible && ++unpinnedSamples < 3) return null;
            unpinnedSamples = 0;
            locked = false;
            if (!visible) return "free";
            return string.Format(CultureInfo.InvariantCulture, "show {0} {1} {2} {3}",
                position.X, position.Y, desktop.Width, desktop.Height);
        }

        public static Point Map(string message, Rectangle viewport)
        {
            string[] fields = message.Split(' ');
            if (fields.Length != 5 || fields[0] != "show" || viewport.Width <= 0 || viewport.Height <= 0)
                throw new InvalidDataException("Invalid cursor update.");
            int Read(int index) {
                if (!int.TryParse(fields[index], NumberStyles.None, CultureInfo.InvariantCulture, out int value))
                    throw new InvalidDataException("Invalid cursor coordinate.");
                return value;
            }
            int Scale(int value, int extent, int pixels) {
                if (value >= extent) throw new InvalidDataException("Cursor outside guest desktop.");
                return (int)(((2L * value + 1) * pixels) / (2L * extent));
            }
            return new Point(viewport.Left + Scale(Read(1), Read(3), viewport.Width),
                viewport.Top + Scale(Read(2), Read(4), viewport.Height));
        }
    }

    // A separate, one-way channel keeps mouse transitions independent of slow agent requests.
    static class CursorChannel
    {
        const string Suffix = ".Cursor1";

        [StructLayout(LayoutKind.Sequential)]
        struct CursorInfo
        {
            public int Size, Flags;
            public IntPtr Handle;
            public Win32.POINT Position;
        }

        [DllImport("user32.dll")] static extern bool GetCursorInfo(ref CursorInfo info);
        [DllImport("user32.dll")] static extern bool GetClipCursor(out Win32.RECT bounds);
        [DllImport("user32.dll")] static extern int GetSystemMetrics(int index);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr CreateWindowEx(int exStyle, string className, string title, uint style,
            int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
        [DllImport("user32.dll")] static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint key, byte alpha, uint flags);
        [DllImport("user32.dll")] static extern bool DestroyWindow(IntPtr hwnd);

        // On takeover RDP can miss the hide transition that happened while input
        // was disabled. Briefly give the guest cursor a non-activating owner so
        // Windows reports the game's hidden cursor again when ownership returns.
        static void RefreshCapture(Win32.POINT point)
        {
            const int noActivate = 0x08000000, toolWindow = 0x80, topmost = 8, layered = 0x80000;
            const uint popup = 0x80000000, alpha = 2;
            IntPtr hwnd = CreateWindowEx(noActivate | toolWindow | topmost | layered, "STATIC", "", popup,
                point.X - 2, point.Y - 2, 5, 5, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (hwnd == IntPtr.Zero) return;
            try {
                if (!SetLayeredWindowAttributes(hwnd, 0, 1, alpha)) return;
                Win32.ShowWindow(hwnd, 4); // SW_SHOWNOACTIVATE
                Thread.Sleep(40);
            }
            finally { DestroyWindow(hwnd); }
        }

        public static void Start(string name, PipeSecurity security, int session, Action<string> log)
        {
            var thread = new Thread(() => {
                while (true) {
                    try {
                        using (var pipe = new NamedPipeServerStream(name + Suffix, PipeDirection.Out, 1,
                            PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 4096, 4096, security)) {
                            pipe.WaitForConnection();
                            if (!Win32.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint pid))
                                throw new Win32Exception(Marshal.GetLastWin32Error());
                            ProcessInfo peer = NativeProcess.Peer(pid);
                            if (!PeerIdentity.IsCaller(peer.ExecutablePath, peer.SessionId, Application.ExecutablePath, session))
                                continue;
                            Publish(pipe);
                        }
                    }
                    catch (IOException) { Thread.Sleep(100); }
                    catch (Exception ex) { log("cursor channel: " + ex.Message); Thread.Sleep(1000); }
                }
            }) { IsBackground = true, Name = "Annex cursor publisher" };
            thread.Start();
        }

        static void Publish(Stream pipe)
        {
            var tracker = new CursorTracker();
            var heartbeat = Stopwatch.StartNew();
            int size = Marshal.SizeOf<CursorInfo>();
            bool first = true;
            while (true) {
                // The returned structure can have cbSize cleared. Initialize every call.
                var info = new CursorInfo { Size = size };
                if (!GetCursorInfo(ref info) || !GetClipCursor(out Win32.RECT bounds))
                    throw new IOException("Cursor unavailable.");
                bool visible = (info.Flags & 1) != 0;
                bool pinned = bounds.Right - bounds.Left <= 1 && bounds.Bottom - bounds.Top <= 1;
                string update = tracker.Update(visible, pinned, new Point(info.Position.X, info.Position.Y),
                    new Size(GetSystemMetrics(0), GetSystemMetrics(1)));
                if (update != null || heartbeat.ElapsedMilliseconds >= 250) {
                    PipeProtocol.WriteText(pipe, update ?? "alive", 500);
                    heartbeat.Restart();
                }
                if (first && update == "lock") RefreshCapture(info.Position);
                first = false;
                Thread.Sleep(8);
            }
        }

        public static void Listen(string root, uint session, Func<bool> active, Action<string> receive)
        {
            string sid;
            using (var identity = WindowsIdentity.GetCurrent()) sid = identity.User.Value;
            string name = PipeIdentity.Name(root, sid, session) + Suffix;
            using (var pipe = new NamedPipeClientStream(".", name, PipeDirection.In,
                PipeOptions.Asynchronous, TokenImpersonationLevel.Identification)) {
                pipe.Connect(500);
                if (!Win32.GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint pid))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                ProcessInfo peer = NativeProcess.Peer(pid);
                bool found = Win32.WTSGetChildSessionId(out uint child);
                if (!PeerIdentity.MatchesChild(session, child, found, (uint)NativeProcess.CurrentSession(), Win32.WTSGetActiveConsoleSessionId())
                    || !PeerIdentity.IsServer(peer.ExecutablePath, peer.SessionId, Application.ExecutablePath, session))
                    throw new UnauthorizedAccessException("Cursor helper identity mismatch.");
                while (active()) {
                    string update = PipeProtocol.ReadText(pipe, 1000);
                    if (update != "alive") receive(update);
                }
            }
        }
    }
}
