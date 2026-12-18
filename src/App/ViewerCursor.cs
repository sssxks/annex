using System;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Annex.Core;
using Annex.Platform;

namespace Annex.App
{
    sealed class ViewerCursor
    {
        // Route relative movement to RDP's focused input window while the guest has a camera lock.
        sealed class RdpMouseCapture
        {
            const ushort GenericDesktop = 1, Mouse = 2;
            const uint Remove = 1, RelativeFlags = 0x230; // NoLegacy (0x30) | CaptureMouse (0x200)

            [StructLayout(LayoutKind.Sequential)]
            struct Device { public ushort Page, Usage; public uint Flags; public IntPtr Target; }

            static readonly uint DeviceSize = (uint)Marshal.SizeOf<Device>();
            [DllImport("user32.dll")] static extern IntPtr GetFocus();
            [DllImport("user32.dll", SetLastError = true)] static extern uint GetRegisteredRawInputDevices([Out] Device[] devices, ref uint count, uint size);
            [DllImport("user32.dll", SetLastError = true)] static extern bool RegisterRawInputDevices(ref Device device, uint count, uint size);

            IntPtr owner;

            static bool ReadMouse(out Device mouse)
            {
                mouse = default;
                uint count = 0;
                if (GetRegisteredRawInputDevices(null, ref count, DeviceSize) != 0) return false;
                if (count == 0) return true;
                var devices = new Device[count];
                uint found = GetRegisteredRawInputDevices(devices, ref count, DeviceSize);
                if (found == uint.MaxValue) return false;
                for (int i = 0; i < found; i++)
                    if (devices[i].Page == GenericDesktop && devices[i].Usage == Mouse) { mouse = devices[i]; break; }
                return true;
            }

            public void Acquire()
            {
                IntPtr input = GetFocus();
                if (input == IntPtr.Zero || Win32.GetClassName(input) != "IHWindowClass") return;
                if (!ReadMouse(out Device current) || current.Usage != 0) return;
                var device = new Device { Page = GenericDesktop, Usage = Mouse, Flags = RelativeFlags, Target = input };
                if (!RegisterRawInputDevices(ref device, 1, DeviceSize)) { AppLog.Write("Cannot resume raw mouse input: " + Marshal.GetLastWin32Error()); return; }
                owner = input;
                Cursor.Hide();
            }

            public void Release()
            {
                if (owner == IntPtr.Zero) return;
                if (ReadMouse(out Device current) && current.Target == owner && current.Flags == RelativeFlags) {
                    var remove = new Device { Page = GenericDesktop, Usage = Mouse, Flags = Remove };
                    if (!RegisterRawInputDevices(ref remove, 1, DeviceSize)) AppLog.Write("Cannot release raw mouse input: " + Marshal.GetLastWin32Error());
                }
                owner = IntPtr.Zero;
                Cursor.Show();
            }
        }

        readonly LauncherWindow window;
        readonly RdpMouseCapture mouse = new RdpMouseCapture();
        readonly string root;
        readonly Func<uint> focusedChild;
        readonly Func<Rectangle> viewport;
        volatile object subscription;
        uint child;
        Rectangle clip;
        long retryAt;

        public ViewerCursor(LauncherWindow window, string root, Func<uint> focusedChild, Func<Rectangle> viewport)
        {
            this.window = window; this.root = root; this.focusedChild = focusedChild; this.viewport = viewport;
            window.Deactivate += delegate { Stop(); };
            window.FormClosing += delegate { Stop(); };
            window.InputModeChanged += allow => { if (!allow) Stop(); };
            window.Move += delegate { if (window.CameraLocked) Confine(); };
            window.ViewportChanged += delegate { if (window.CameraLocked) Confine(); };
        }

        public void Stop(bool failed = false)
        {
            subscription = null; child = 0;
            if (!failed) retryAt = 0;
            Release();
        }

        void Release()
        {
            mouse.Release();
            window.CameraLocked = false;
            // ClipCursor is desktop-wide. Leave another application's clip alone.
            if (!clip.IsEmpty && Cursor.Clip == clip) Cursor.Clip = Rectangle.Empty;
            clip = Rectangle.Empty;
        }

        void Confine()
        {
            if (focusedChild() != child) { Stop(); return; }
            Rectangle bounds = Rectangle.Intersect(viewport(), SystemInformation.VirtualScreen);
            if (bounds.Width <= 0 || bounds.Height <= 0) { Stop(); return; }
            Rectangle current = Cursor.Clip;
            if (current != SystemInformation.VirtualScreen && current != clip) return;
            Cursor.Clip = clip = bounds;
        }

        void Apply(object token, string update)
        {
            if (subscription != token) return;
            if (focusedChild() != child) { Stop(); return; }
            if (update == "lock" || update == "resume") {
                mouse.Acquire(); window.CameraLocked = true; Confine();
            } else if (window.CameraLocked) {
                Release();
                if (update == "free") return;
                try { Cursor.Position = CursorTracker.Map(update, viewport()); }
                catch (InvalidDataException ex) { AppLog.Write("cursor: " + ex.Message); }
            }
        }

        public void Poll(long now)
        {
            uint target = focusedChild();
            if (target == child) return;
            if (child != 0) Stop();
            if (target == 0 || now < retryAt) return;
            child = target;
            var token = new object();
            subscription = token; retryAt = now + 2000;
            _ = Task.Factory.StartNew(() => Listen(token, target), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        void Listen(object token, uint target)
        {
            try { CursorChannel.Listen(root, target, () => subscription == token, update => window.BeginInvoke(new Action(() => Apply(token, update)))); }
            catch (TimeoutException) { } // Older agents have no cursor channel.
            catch (IOException) { }
            catch (Exception ex) { AppLog.Write("cursor: " + ex.Message); }
            finally {
                try { window.BeginInvoke(new Action(() => { if (subscription == token) Stop(true); })); }
                catch (InvalidOperationException) { } // Window closed.
            }
        }
    }
}
