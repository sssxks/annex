using System;
using System.IO;
using System.Linq;
using System.Threading;

namespace Annex.Core
{
    // File events can arrive in bursts, including rename-over saves. Only the launcher
    // thread reads a snapshot and publishes it, after one quiet 250 ms timer interval.
    sealed class DisplayConfigMonitor : IDisposable
    {
        readonly string root;
        readonly FileSystemWatcher watcher;
        int changed;
        bool pending;
        int retries;
        public string LastError { get; private set; }

        public Config Current { get; private set; } = Config.Default();
        public event Action<Config> AddressChanged;
        public event Action<ResolutionPreset[]> PresetsChanged;
        public event Action<DisplaySettings> DisplayChanged;
        public event Action<string> Invalid;

        public DisplayConfigMonitor(string root)
        {
            this.root = root;
            watcher = new FileSystemWatcher(root, ConfigStore.FileName) {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size
            };
            watcher.Changed += Changed;
            watcher.Created += Changed;
            watcher.Deleted += Changed;
            watcher.Renamed += Changed;
            watcher.Error += delegate { Interlocked.Exchange(ref changed, 1); };
            watcher.EnableRaisingEvents = true;
        }

        void Changed(object sender, FileSystemEventArgs args) => Interlocked.Exchange(ref changed, 1);

        public void Tick()
        {
            if (Interlocked.Exchange(ref changed, 0) != 0) {
                pending = true;
                retries = 0;
            } else if (pending) Reload();
        }

        public void Reload()
        {
            pending = false;
            Config next;
            try {
                next = ConfigStore.ReadDisplayConfig(root);
            } catch (Exception ex) {
                if (ex is IOException && retries++ < 3) { pending = true; return; }
                if (LastError != ex.Message) Invalid?.Invoke(ex.Message);
                LastError = ex.Message;
                return;
            }

            LastError = null;
            Config previous = Current;
            Current = next;
            if (previous.AddressKey != next.AddressKey || previous.CustomHost != next.CustomHost || previous.SingBoxUrl != next.SingBoxUrl)
                AddressChanged?.Invoke(next);
            if (!previous.Presets.Select(Key).SequenceEqual(next.Presets.Select(Key)))
                PresetsChanged?.Invoke(next.Presets);
            DisplaySettings a = previous.Display, b = next.Display;
            if (a.Width != b.Width || a.Height != b.Height || a.Scale != b.Scale)
                DisplayChanged?.Invoke(b);
        }

        static (int, int, int, string) Key(ResolutionPreset p) => (p.Width, p.Height, p.Scale, p.Tag);

        public void Dispose() => watcher.Dispose();
    }
}
