using System;
using System.Diagnostics;
using System.Threading;
using System.Windows.Forms;
using Annex.Platform;

namespace Annex.Hud
{
    // One compositor wait shared by every animated surface in a launcher.
    sealed class FrameClock
    {
        readonly Control owner;
        readonly Action advance;
        bool pending;
        long requestedAt;

        public FrameClock(Control owner, Action advance)
        {
            this.owner = owner;
            this.advance = advance;
        }

        public void Request()
        {
            if (pending || !owner.IsHandleCreated || owner.IsDisposed) return;
            pending = true;
            requestedAt = Stopwatch.GetTimestamp();
            ThreadPool.QueueUserWorkItem(WaitForFrame);
        }

        // The input poll also provides a watchdog when composition stalls.
        public void Poll()
        {
            if (!pending || Stopwatch.GetTimestamp() - requestedAt >= Stopwatch.Frequency / 25)
                advance();
        }

        void WaitForFrame(object state)
        {
            long start = Stopwatch.GetTimestamp();
            bool synced = false;
            try { synced = Win32.DwmFlush() == 0; }
            catch (Exception ex) when (ex is DllNotFoundException || ex is EntryPointNotFoundException) { }
            if (!synced) Thread.Sleep(15);
            else if (Stopwatch.GetTimestamp() - start < Stopwatch.Frequency / 1000) Thread.Sleep(2);
            try { owner.BeginInvoke(new Action(Ready)); }
            catch (InvalidOperationException) { } // Launcher closed during the wait.
        }

        void Ready()
        {
            pending = false;
            advance();
        }
    }
}
