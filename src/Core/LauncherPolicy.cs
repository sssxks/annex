using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace Annex.Core
{
    sealed class DisplaySettings
    {
        public int Width { get; }
        public int Height { get; }
        public int Scale { get; }
        public double AspectRatio => Height > 0 ? (double)Width / Height : 16.0 / 9.0;

        DisplaySettings(int width, int height, int scale) { Width = width; Height = height; Scale = scale; }

        internal static bool ValidScale(int scale) => scale == 0 || (scale >= 100 && scale <= 500);

        public DisplaySettings WithResolution(int width, int height, int? scale = null) =>
            width < ResolutionPresets.MinDimension || width > ResolutionPresets.MaxDimension
            || height < ResolutionPresets.MinDimension || height > ResolutionPresets.MaxDimension
                ? throw new ArgumentOutOfRangeException(nameof(width))
                : new DisplaySettings(width, height, scale ?? Scale);

        public string Format()
        {
            string size = Width.ToString(CultureInfo.InvariantCulture) + "x" + Height.ToString(CultureInfo.InvariantCulture);
            return Scale > 0 ? size + "x" + Scale.ToString(CultureInfo.InvariantCulture) : size;
        }

        public static DisplaySettings Parse(string text)
        {
            var defaults = new DisplaySettings(1920, 1080, 0);
            if (text == null) return defaults;
            string[] parts = text.Trim().ToLowerInvariant().Split('x');
            int scale = 0;
            if ((parts.Length != 2 && parts.Length != 3)
                || !int.TryParse(parts[0].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int width)
                || !int.TryParse(parts[1].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int height)
                || width < ResolutionPresets.MinDimension || width > ResolutionPresets.MaxDimension
                || height < ResolutionPresets.MinDimension || height > ResolutionPresets.MaxDimension
                || (parts.Length == 3 && (!int.TryParse(parts[2].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out scale) || !ValidScale(scale))))
                return defaults;
            return new DisplaySettings(width, height, scale);
        }
    }

    sealed class ResolutionPreset
    {
        public readonly int Width, Height;
        public readonly string Tag;
        public readonly int? Scale;
        public ResolutionPreset(int width, int height, string tag = "", int? scale = null) { Scale = scale; Width = width; Height = height; Tag = (tag ?? "").Trim(); }
        public string Label => Width.ToString(CultureInfo.InvariantCulture) + " \u00D7 " + Height.ToString(CultureInfo.InvariantCulture)
            + (Scale == null ? "" : Scale == 0 ? " (Auto)" : " (" + Scale.Value.ToString(CultureInfo.InvariantCulture) + "%)");
        public string DisplayTag => Tag.Length > 0 ? Tag : ResolutionPresets.FormatTag(Width, Height);
    }

    static class ResolutionPresets
    {
        public const int MinDimension = 200;
        public const int MaxDimension = 8192;
        public const int MaxCount = 20;
        static readonly Regex LinePattern = new Regex(@"^(\d+)\s*[xX\u00D7*,]\s*(\d+)(?:[xX](\d+))?(?:\s+(.+))?$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

        public static ResolutionPreset[] Defaults() => new[] {
            new ResolutionPreset(1280, 720, "720p"),
            new ResolutionPreset(1920, 1080, "1080p"),
            new ResolutionPreset(2560, 1440, "1440p")
        };

        public static string FormatTag(int width, int height)
        {
            if (width == 1280 && height == 720) return "720p";
            if (width == 1920 && height == 1080) return "1080p";
            if (width == 2560 && height == 1440) return "1440p";
            if (width == 3840 && height == 2160) return "4K";
            return FormatAspectRatio(width, height);
        }

        public static string FormatAspectRatio(int width, int height)
        {
            if (width <= 0 || height <= 0) return "";
            int a = width, b = height;
            while (b != 0) { int t = a % b; a = b; b = t; }
            int g = a > 0 ? a : 1, rw = width / g, rh = height / g;
            if (rw == 8 && rh == 5) return "16:10";
            if (rw == 5 && rh == 8) return "10:16";
            if ((rw == 64 && rh == 27) || (rw == 43 && rh == 18)) return "21:9";
            if ((rw == 27 && rh == 64) || (rw == 18 && rh == 43)) return "9:21";
            if (rw <= 32 && rh <= 32) return rw.ToString(CultureInfo.InvariantCulture) + ":" + rh.ToString(CultureInfo.InvariantCulture);
            return width >= height
                ? (width / (double)height).ToString("0.##", CultureInfo.InvariantCulture) + ":1"
                : "1:" + (height / (double)width).ToString("0.##", CultureInfo.InvariantCulture);
        }

        public static bool TryParseLine(string raw, out ResolutionPreset preset)
        {
            preset = null;
            if (string.IsNullOrWhiteSpace(raw)) return false;
            string line = raw.Trim();
            if (line[0] == '#' || line[0] == ';') return false;
            int hash = line.IndexOf('#');
            if (hash >= 0) line = line.Substring(0, hash).Trim();
            Match m = LinePattern.Match(line);
            if (!m.Success
                || !int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int width)
                || !int.TryParse(m.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int height)
                || width < MinDimension || width > MaxDimension || height < MinDimension || height > MaxDimension)
                return false;
            int? scale = null;
            if (m.Groups[3].Success) {
                if (!int.TryParse(m.Groups[3].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int value)
                    || !DisplaySettings.ValidScale(value)) return false;
                scale = value;
            }
            string tag = m.Groups[4].Value.Trim();
            if (tag.Length > 24) tag = tag.Substring(0, 24).Trim();
            preset = new ResolutionPreset(width, height, tag, scale);
            return true;
        }

        public static ResolutionPreset FindActive(ResolutionPreset[] options, int width, int height, int scale)
        {
            ResolutionPreset inherited = null;
            foreach (ResolutionPreset option in options) {
                if (option == null || option.Width != width || option.Height != height) continue;
                if (option.Scale == scale) return option;
                if (!option.Scale.HasValue) inherited = option;
            }
            return inherited;
        }

        public static ResolutionPreset[] FromLines(IEnumerable<string> lines)
        {
            if (lines == null) return Defaults();
            var list = new List<ResolutionPreset>();
            var seen = new HashSet<(int Width, int Height, int? Scale)>();
            foreach (string raw in lines) {
                if (list.Count >= MaxCount) break;
                if (TryParseLine(raw, out ResolutionPreset item) && seen.Add((item.Width, item.Height, item.Scale)))
                    list.Add(item);
            }
            return list.Count > 0 ? list.ToArray() : Defaults();
        }

        public static ResolutionPreset[] Parse(string text) =>
            string.IsNullOrWhiteSpace(text) ? Defaults() : FromLines(text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries));
    }

    sealed class ChildSessionController
    {
        readonly Func<uint> getChildSession;
        readonly Action<uint> logoff;
        public ChildSessionController(Func<uint> getChildSession, Action<uint> logoff) { this.getChildSession = getChildSession; this.logoff = logoff; }
        public void EndSession(uint currentSession, uint consoleSession) => EndConfirmedSession(getChildSession(), currentSession, consoleSession);

        public void EndConfirmedSession(uint approvedChild, uint currentSession, uint consoleSession)
        {
            uint child = getChildSession();
            if (child != approvedChild) throw new InvalidOperationException("The Annex desktop changed after confirmation. Review it before signing out.");
            if (child == uint.MaxValue || child == 0 || child == currentSession || child == consoleSession)
                throw new InvalidOperationException("No Annex desktop belonging to this launcher is available to sign out.");
            logoff(child);
        }
    }

    sealed class RdpScaleSettings
    {
        readonly Func<string, object> getProperty;
        readonly Action<string, object> setProperty;
        object originalDesktopScale, originalDeviceScale;
        bool captured, overridden;

        public RdpScaleSettings(Func<string, object> getProperty, Action<string, object> setProperty) { this.getProperty = getProperty; this.setProperty = setProperty; }

        public void Apply(int scale)
        {
            if (scale > 0) {
                if (!captured) {
                    originalDesktopScale = getProperty("DesktopScaleFactor");
                    originalDeviceScale = getProperty("DeviceScaleFactor");
                    captured = true;
                }
                overridden = true;
                setProperty("DesktopScaleFactor", (uint)scale);
                setProperty("DeviceScaleFactor", (uint)180);
            } else if (overridden) {
                setProperty("DesktopScaleFactor", originalDesktopScale);
                setProperty("DeviceScaleFactor", originalDeviceScale);
                overridden = false;
            }
        }
    }

    static class LauncherPolicy
    {
        static readonly HostSnapshot localOnlySnapshot = new HostSnapshot(HostState.Waiting, "Local desktop only.", 0);
        public static HostSnapshot LocalOnlySnapshot() => localOnlySnapshot;

        public static HostSnapshot ForSession(HostSnapshot previous, uint oldChild, uint newChild, bool localOnly = false)
        {
            if (localOnly) return localOnlySnapshot;
            if (newChild == 0) return oldChild == 0 ? previous : new HostSnapshot(HostState.Waiting, "Attach the Annex desktop to check or start its streaming host.", 0);
            return oldChild != newChild ? new HostSnapshot(HostState.Checking, "Checking the host in the attached Annex desktop...", 0) : previous;
        }

        public static HostSnapshot DiscoverySnapshot(HostDiscoveryResult found, bool attached)
        {
            if (found.Installations.Length == 0) {
                if (found.Diagnostics.Length != 0) return new HostSnapshot(HostState.Unknown, "Host discovery could not finish or verify an installation. Refresh or Browse to the host EXE. You can still start and use the Annex desktop.", 0);
                return new HostSnapshot(HostState.Missing, "No streaming host detected. Install Sunshine (the portable zip works) or Apollo to stream; you can still start and use the Annex desktop.", 0);
            }
            if (!found.Installations.Any(HostSelection.Usable))
                return new HostSnapshot(HostState.Missing, "No host for the Annex desktop yet. VibePollo is your main host and can't run a second copy here. Install Sunshine (the portable zip works); your main host stays as it is.", 0);
            return new HostSnapshot(attached ? HostState.Checking : HostState.Waiting, attached ? "Choose the host to use in the Annex desktop." : "A streaming host was detected. Start the Annex desktop to choose and run its separate instance.", 0);
        }

        public static bool CanStartHost(HostSnapshot status, bool connected) =>
            connected && HostConfiguration.IsValidPort(status.BasePort) && (status.State == HostState.Stopped || status.State == HostState.Error);

        public static string SettingsUrl(HostSnapshot status) =>
            status.State == HostState.Running && HostConfiguration.IsValidPort(status.BasePort)
                ? "https://127.0.0.1:" + (status.BasePort + 1).ToString(CultureInfo.InvariantCulture) + "/" : null;

        public static string PairingInstructions(string computerName, HostSnapshot status, string hostName = "Sunshine")
        {
            string url = SettingsUrl(status);
            if (url == null)
                return ("Start the Annex desktop and " + hostName + " first, or wait for startup to finish. Resolve any setup or helper error shown above.\n\nPairing uses a browser on your normal desktop; a browser inside the Annex desktop is not required.").Replace("\n", Environment.NewLine);
            string address = computerName + ":" + status.BasePort.ToString(CultureInfo.InvariantCulture);
            return ("1. Open " + url + " in a browser on your normal desktop. No browser is needed inside the Annex desktop.\n\n" +
                "2. First time only: accept Sunshine's local certificate and create a Sunshine login. It is separate from your Windows password.\n\n" +
                "3. In Moonlight on your phone, tablet or TV, add " + address + ". If the name does not resolve, use this PC's LAN IP. Moonlight then shows a PIN.\n\n" +
                "4. In Sunshine's PIN tab, enter that PIN and a device name, then choose Desktop in Moonlight. Keep Annex open; minimize it to the tray while playing.").Replace("Sunshine", hostName).Replace("\n", Environment.NewLine);
        }
    }

    sealed class HostAutoStartPolicy
    {
        uint child;
        bool handled;
        string selection;

        public bool ShouldStart(uint session, HostState state, bool connected) => ShouldStart(session, "legacy", state, connected);

        public bool ShouldStart(uint session, string selected, HostState state, bool connected)
        {
            if (session != child || selected != selection) { child = session; selection = selected; handled = false; }
            if (state == HostState.Running) { handled = true; return false; }
            if (!connected || session == 0 || string.IsNullOrEmpty(selected) || selected == HostSelection.NoneId || state != HostState.Stopped || handled) return false;
            handled = true;
            return true;
        }

        public void Suppress(uint session, string selected)
        {
            if (session == 0 || string.IsNullOrEmpty(selected)) return;
            child = session; selection = selected; handled = true;
        }
    }

    static class RdpInputSettings
    {
        public static string Apply(dynamic client, bool remoteShortcuts)
        {
            try { client.SecuredSettings2.KeyboardHookMode = remoteShortcuts ? 1 : 0; return null; }
            catch (Exception ex) { return HostInstallation.Limit("Remote keyboard routing could not be set. " + ex.Message, 512); }
        }

        public static void Connect(dynamic client, Action<string> report)
        {
            string diagnostic = Apply(client, true);
            if (diagnostic != null) report(diagnostic);
            client.Connect();
        }
    }

    sealed class SessionRequestGate
    {
        uint child;
        bool connected, closed;
        string selection;
        public int Generation { get; private set; }
        public void Update(uint session, bool attached) { if (child != session || connected != attached) { child = session; connected = attached; Generation++; } }
        public bool Accepts(int generation, uint session) => !closed && connected && session == child && generation == Generation;
        public void Select(string identity) { if (selection != identity) { selection = identity; Generation++; } }
        public void Close() { closed = true; Generation++; }
    }

    sealed class SessionConfirmation
    {
        readonly SessionRequestGate gate;
        readonly int generation;
        public uint Child { get; }
        public SessionConfirmation(SessionRequestGate gate, uint child) { this.gate = gate; generation = gate.Generation; Child = child; }
        public bool CanProceed(uint currentChild) => currentChild == Child && gate.Accepts(generation, Child);
    }

    enum PhaseKind { SetupRequired, Idle, Prompting, Connecting, Connected, Canceling, Reconnecting, SigningOut, Exiting }

    abstract class SessionPhase
    {
        public readonly PhaseKind Kind;
        SessionPhase(PhaseKind kind) { Kind = kind; }

        public static readonly SessionPhase SetupRequired = new Marker(PhaseKind.SetupRequired);
        public static readonly SessionPhase Idle = new Marker(PhaseKind.Idle);
        public static readonly SessionPhase Prompting = new Marker(PhaseKind.Prompting);
        public static readonly SessionPhase Canceling = new Marker(PhaseKind.Canceling);
        public static readonly SessionPhase Exiting = new Marker(PhaseKind.Exiting);

        public bool IsEnding => Kind == PhaseKind.SigningOut || Kind == PhaseKind.Exiting;
        public bool CanConnect => Kind == PhaseKind.Idle || Kind == PhaseKind.Reconnecting;

        sealed class Marker : SessionPhase { public Marker(PhaseKind kind) : base(kind) { } }

        public sealed class Connecting : SessionPhase
        {
            public readonly long StartedAt;
            public readonly bool PasswordUnverified, ReclaimedOrphan;
            public bool SawRdpProgress;
            public Connecting(long startedAt, bool passwordUnverified, bool reclaimedOrphan) : base(PhaseKind.Connecting)
            { StartedAt = startedAt; PasswordUnverified = passwordUnverified; ReclaimedOrphan = reclaimedOrphan; }
        }

        public sealed class Connected : SessionPhase
        {
            public readonly long ConnectedAt;
            public uint Child, SyncedNoneChild;
            public long ChildSince, LastBackdropAt;
            public bool ViewerShown;
            public Connected(long connectedAt) : base(PhaseKind.Connected) { ConnectedAt = ChildSince = connectedAt; }
        }

        public sealed class Reconnecting : SessionPhase
        {
            public readonly bool UserInitiated, ReclaimedOrphan;
            public readonly long ReadyAt;
            public Reconnecting(bool userInitiated, long readyAt, bool reclaimedOrphan) : base(PhaseKind.Reconnecting)
            { UserInitiated = userInitiated; ReadyAt = readyAt; ReclaimedOrphan = reclaimedOrphan; }
        }

        public sealed class SigningOut : SessionPhase
        {
            public readonly long StartedAt;
            public SigningOut(long startedAt) : base(PhaseKind.SigningOut) { StartedAt = startedAt; }
        }
    }

    enum AgentOpKind { Host, QuickAppsRefresh, QuickAppLaunch, AppPicker }

    sealed class AgentOperation
    {
        public readonly AgentOpKind Kind;
        public readonly AgentRequest Request;
        public readonly bool Quiet;
        AgentOperation(AgentOpKind kind, AgentRequest request, bool quiet) { Kind = kind; Request = request; Quiet = quiet; }
        public static AgentOperation Host(AgentRequest request, bool quiet) => new AgentOperation(AgentOpKind.Host, request, quiet);
        public static AgentOperation QuickAppsRefresh() => new AgentOperation(AgentOpKind.QuickAppsRefresh, new AgentRequest { Command = "LIST_APPS" }, true);
        public static AgentOperation QuickAppLaunch(string appId) => new AgentOperation(AgentOpKind.QuickAppLaunch, new AgentRequest { Command = "LAUNCH_APP", AppId = appId }, false);
        public static AgentOperation AppPicker(AgentRequest request) => new AgentOperation(AgentOpKind.AppPicker, request, false);
    }

    sealed class AgentRpcQueue
    {
        AgentOperation active, queued;
        bool pendingAutoStart;
        public bool IsBusy => active != null;

        public bool TryBegin(AgentOperation op)
        {
            if (op == null) throw new ArgumentNullException(nameof(op));
            if (active == null) { active = op; return true; }
            if (!op.Quiet || (queued == null && op.Kind == AgentOpKind.QuickAppsRefresh)) queued = op;
            return false;
        }

        public void DeferAutoStart() { pendingAutoStart = true; }
        public bool TakeAutoStart() { bool v = pendingAutoStart; pendingAutoStart = false; return v; }
        public AgentOperation Finish() { active = null; AgentOperation next = queued; queued = null; return next; }
        public void ClearPending() { queued = null; pendingAutoStart = false; }
    }
}
