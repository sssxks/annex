using System;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Annex.Core;
using Annex.Platform;

namespace Annex.App
{
    sealed class ViewerCursor
    {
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
            this.window = window;
            this.root = root;
            this.focusedChild = focusedChild;
            this.viewport = viewport;
            window.Deactivate += delegate { Stop(); };
            window.FormClosing += delegate { Stop(); };
            window.InputModeChanged += allow => { if (!allow) Stop(); };
            window.Move += delegate { if (window.CameraLocked) Confine(); };
            window.Resize += delegate { if (window.CameraLocked) Confine(); };
        }

        public void Stop(bool failed = false)
        {
            subscription = null;
            child = 0;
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
            clip = bounds;
            Cursor.Clip = bounds;
        }

        void Apply(object token, string update)
        {
            if (subscription != token) return;
            if (focusedChild() != child) { Stop(); return; }
            if (update == "lock" || update == "resume") {
                if (update == "resume") mouse.Resume();
                window.CameraLocked = true;
                Confine();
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
            subscription = token;
            retryAt = now + 2000;
            _ = Task.Factory.StartNew(() => Listen(token, target), CancellationToken.None,
                TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        void Listen(object token, uint target)
        {
            try {
                CursorChannel.Listen(root, target, () => subscription == token,
                    update => window.BeginInvoke(new Action(() => Apply(token, update))));
            }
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
