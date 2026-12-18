using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Annex.Platform;

namespace Annex.Core
{
    enum HostState { Waiting, Checking, Stopped, Starting, Running, Missing, Unknown, Unavailable, Error }

    sealed class HostSnapshot
    {
        public HostState State { get; }
        public string Message { get; }
        public int BasePort { get; }
        public HostSnapshot(HostState state, string message, int basePort) { State = state; Message = HostInstallation.Limit(message, 512); BasePort = basePort; }
    }

    sealed class HostConfiguration
    {
        public string ExecutablePath { get; private set; }
        public string ConfigPath { get; private set; }

        public static HostConfiguration Load(string baseDirectory)
        {
            string root = Path.GetFullPath(baseDirectory);
            return new HostConfiguration {
                ExecutablePath = Path.Combine(root, "Sunshine", "Sunshine", "sunshine.exe"),
                ConfigPath = Path.Combine(root, "Sunshine", "Sunshine", "config", "sunshine.conf")
            };
        }

        public static bool IsValidPort(int port) => port >= 6 && port <= 65514;

        public static int ParsePort(string text)
        {
            int port = 47989;
            bool found = false;
            foreach (string source in (text ?? "").Split('\n')) {
                string line = source.Split('#')[0].Trim();
                int equals = line.IndexOf('=');
                if (equals < 0) {
                    if (line == "port" || line.StartsWith("port ", StringComparison.Ordinal))
                        throw new InvalidDataException("Use port = <number> in sunshine.conf.");
                    continue;
                }
                if (line.Substring(0, equals).Trim() != "port") continue;
                if (found || !int.TryParse(line.Substring(equals + 1).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out port) || !IsValidPort(port))
                    throw new InvalidDataException("sunshine.conf must contain one valid base port from 6 to 65514.");
                found = true;
            }
            return port;
        }
    }

    sealed class ProcessInfo
    {
        public int SessionId { get; }
        public string ExecutablePath { get; }
        public bool InspectionDenied { get; }
        public int ProcessId { get; }
        public long StartTimeUtcTicks { get; }
        public string ConfigPath { get; }

        public ProcessInfo(int sessionId, string executablePath, bool inspectionDenied, int pid = 0, long ticks = 0, string configPath = null)
        {
            SessionId = sessionId; ExecutablePath = executablePath; InspectionDenied = inspectionDenied;
            ProcessId = pid; StartTimeUtcTicks = ticks; ConfigPath = configPath;
        }
    }

    sealed class HostController
    {
        public static Func<int, bool> WebReady = port => {
            try { return System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(e => e.Port == port + 1); }
            catch (Exception) { return true; }
        };
        public static Func<int, int> ListenerProcess = TcpListeners.OwnerOf;
        public static TimeSpan StallAfter = TimeSpan.FromSeconds(150);
        public static Func<DateTime> UtcNow = () => DateTime.UtcNow;
        public static Action<ProcessInfo> EndStalled = NativeProcess.EndStalledHost;
        const string StalledMessage = "Sunshine stopped answering. This happens after Apply or Restart on its web page: Sunshine only comes back by itself when it runs as a Windows service. Choose Start Host to run it again.";
        static readonly Dictionary<string, ProcessInfo> stalled = new Dictionary<string, ProcessInfo>(StringComparer.Ordinal);

        readonly object gate = new object();
        readonly HostProfile profile;
        readonly int sessionId;
        readonly Func<ProcessInfo[]> processes;
        readonly Func<HostLaunchReceipt> profileLaunch;
        HostLaunchReceipt receipt;
        int webSeenProcess;
        bool starting;
        string lastError;

        public HostController(HostProfile profile, int sessionId, Func<ProcessInfo[]> processes, Func<HostLaunchReceipt> launch)
        {
            if (sessionId <= 0) throw new ArgumentOutOfRangeException(nameof(sessionId));
            this.profile = profile ?? throw new ArgumentNullException(nameof(profile));
            this.sessionId = sessionId;
            this.processes = processes;
            profileLaunch = launch;
            receipt = StateStore.GetLaunchReceipt(profile.InstallRoot, profile.ReceiptKey);
        }

        string ExecutablePath => profile.Installation.ExecutablePath;
        string ConfigPath => profile.ConfigPath;
        string StallPrefix => (ExecutablePath ?? "").ToUpperInvariant() + "|";
        string StallKey(ProcessInfo p) => StallPrefix + p.ProcessId + ":" + p.StartTimeUtcTicks;
        bool IsStalled(ProcessInfo p) { lock (stalled) return stalled.ContainsKey(StallKey(p)); }
        ProcessInfo[] StalledHosts() { lock (stalled) return stalled.Where(e => e.Key.StartsWith(StallPrefix, StringComparison.Ordinal)).Select(e => e.Value).ToArray(); }

        public static bool SamePath(string left, string right)
        {
            if (string.IsNullOrEmpty(left) || string.IsNullOrEmpty(right)) return false;
            try { return string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase); }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException) { return false; }
        }

        public HostSnapshot GetStatus() { lock (gate) return Inspect(); }
        public bool StartInProgress { get { lock (gate) return starting; } }

        HostSnapshot Inspect()
        {
            if (!File.Exists(ExecutablePath))
                return new HostSnapshot(HostState.Missing, "Sunshine is not installed here. Run scripts\\setup.ps1 from the portable ZIP as administrator.", 0);
            if (!File.Exists(ConfigPath))
                return new HostSnapshot(HostState.Missing, "Sunshine configuration is missing. Run setup to create the host configuration.", 0);
            int port;
            try { port = HostConfiguration.ParsePort(HostProfiles.ReadConfiguration(ConfigPath)); }
            catch (Exception ex) { return new HostSnapshot(HostState.Error, "Cannot read Sunshine settings: " + ex.Message, 0); }
            try { if (profile.CurrentIdentity() != profile.Identity) return new HostSnapshot(HostState.Unknown, "Host settings changed. Refresh the selected host before starting or pairing.", 0); }
            catch (Exception ex) { return new HostSnapshot(HostState.Error, "Cannot verify host settings: " + ex.Message, 0); }

            bool unknown = false;
            try {
                ProcessInfo[] list = processes();
                lock (stalled) foreach (string key in stalled.Keys.Where(k => k.StartsWith(StallPrefix, StringComparison.Ordinal) && !list.Any(p => StallKey(p) == k)).ToArray()) stalled.Remove(key);
                foreach (ProcessInfo process in list) {
                    if (process.SessionId >= 0 && process.SessionId != sessionId) continue;
                    if (process.InspectionDenied) { unknown = true; continue; }
                    if (process.SessionId == sessionId && SamePath(process.ExecutablePath, ExecutablePath)) {
                        if (IsStalled(process)) continue;
                        if (!OwnProcess(process, port)) { unknown = true; continue; }
                        if (!WebReady(port)) {
                            bool lostWeb = webSeenProcess == process.ProcessId;
                            bool tooLong = process.StartTimeUtcTicks > 0 && UtcNow().Ticks - process.StartTimeUtcTicks > StallAfter.Ticks;
                            if (!starting && (lostWeb || tooLong)) { lock (stalled) stalled[StallKey(process)] = process; webSeenProcess = 0; return new HostSnapshot(HostState.Error, StalledMessage, port); }
                            lastError = null;
                            return new HostSnapshot(HostState.Starting, "Sunshine is starting up. Settings and pairing are ready in about half a minute.", port);
                        }
                        lastError = null; webSeenProcess = process.ProcessId;
                        return new HostSnapshot(HostState.Running, "The host is running in the Annex desktop. Streaming still depends on host capture and client settings." + (ElevationPolicy.LastLaunchNote ?? ""), port);
                    }
                }
            } catch (Exception ex) { return new HostSnapshot(HostState.Unknown, "Cannot inspect the host process: " + ex.Message, port); }

            if (starting) return new HostSnapshot(HostState.Starting, "Starting Sunshine. Approve Windows elevation inside the Annex desktop if asked.", port);
            if (StalledHosts().Length > 0 && lastError == null) return new HostSnapshot(HostState.Error, StalledMessage, port);
            if (unknown) return new HostSnapshot(HostState.Unknown, "A host may already be running, but its process or configuration could not be verified. Another will not be started. Restart that host through Annex to identify its settings.", 0);
            if (lastError != null) return new HostSnapshot(HostState.Error, lastError, port);
            return new HostSnapshot(HostState.Stopped, "Sunshine is off in the Annex desktop. Start it to make this desktop available to your client.", port);
        }

        bool OwnProcess(ProcessInfo process, int port)
        {
            if (process.ConfigPath != null) return SamePath(process.ConfigPath, ConfigPath);
            if (receipt != null && receipt.SameProcess(process)) return true;
            int owner = 0;
            try { if (HostConfiguration.IsValidPort(port)) owner = ListenerProcess(port + 1); } catch (Exception) { }
            return owner > 0 && owner == process.ProcessId;
        }

        public HostSnapshot RequestStart()
        {
            lock (gate) {
                HostSnapshot current = Inspect();
                if (starting || (current.State != HostState.Stopped && current.State != HostState.Error) || !HostConfiguration.IsValidPort(current.BasePort)) return current;
                starting = true;
                lastError = null;
                var worker = new Thread(() => {
                    string error = null;
                    try {
                        foreach (ProcessInfo old in StalledHosts()) { try { EndStalled(old); } catch (Exception) { } }
                        HostLaunchReceipt launched = profileLaunch();
                        if (launched == null || launched.ProfileIdentity != profile.Identity) throw new IOException("The launched host did not return a matching process identity.");
                        try { StateStore.SetLaunchReceipt(profile.InstallRoot, profile.ReceiptKey, launched); } catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
                        lock (gate) { receipt = launched; }
                    } catch (Win32Exception ex) {
                        error = ex.NativeErrorCode == 1223 ? "Windows canceled Sunshine startup. You can try again and approve elevation inside the Annex desktop." : "Could not start Sunshine: " + ex.Message;
                    } catch (Exception ex) {
                        error = "Could not start Sunshine: " + ex.Message;
                    } finally { lock (gate) { starting = false; lastError = error; } }
                }) { IsBackground = true };
                worker.SetApartmentState(ApartmentState.STA);
                worker.Start();
                return new HostSnapshot(HostState.Starting, "Starting Sunshine. Check the Annex desktop for the Windows elevation prompt.", current.BasePort);
            }
        }

        public HostSnapshot RequestStop()
        {
            lock (gate) {
                if (starting || !File.Exists(ConfigPath)) return Inspect();
                int port;
                try { port = HostConfiguration.ParsePort(HostProfiles.ReadConfiguration(ConfigPath)); }
                catch (Exception) { return Inspect(); }
                try {
                    foreach (ProcessInfo process in processes()) {
                        if (process.InspectionDenied || process.SessionId != sessionId || !SamePath(process.ExecutablePath, ExecutablePath) || !OwnProcess(process, port)) continue;
                        EndStalled(process);
                    }
                    webSeenProcess = 0; lastError = null;
                } catch (Exception ex) { lastError = "Could not stop host: " + ex.Message; }
                return Inspect();
            }
        }
    }

    static class TcpListeners
    {
        [DllImport("iphlpapi.dll")]
        static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool order, int family, int tableClass, uint reserved);

        public static int OwnerOf(int port)
        {
            foreach (int family in new[] { 2, 23 }) {
                int rowSize = family == 2 ? 24 : 56, portOffset = family == 2 ? 8 : 20, pidOffset = family == 2 ? 20 : 52;
                int size = 0;
                GetExtendedTcpTable(IntPtr.Zero, ref size, false, family, 3, 0);
                for (int attempt = 0; attempt < 3 && size > 0; attempt++) {
                    IntPtr table = Marshal.AllocHGlobal(size);
                    try {
                        uint result = GetExtendedTcpTable(table, ref size, false, family, 3, 0);
                        if (result == 122) continue;
                        if (result != 0) break;
                        int count = Marshal.ReadInt32(table);
                        for (int i = 0; i < count; i++) {
                            IntPtr row = table + 4 + i * rowSize;
                            int raw = Marshal.ReadInt32(row, portOffset);
                            if (((raw & 0xFF) << 8 | (raw >> 8) & 0xFF) == port) return Marshal.ReadInt32(row, pidOffset);
                        }
                        break;
                    } finally { Marshal.FreeHGlobal(table); }
                }
            }
            return 0;
        }
    }
}
