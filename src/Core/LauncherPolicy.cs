using System;
using System.Globalization;
using System.Linq;

namespace Annex.Core
{
    static class LauncherPolicy
    {
        static readonly HostSnapshot localOnlySnapshot = new HostSnapshot(HostState.Waiting, "Local desktop only.", 0);
        public static HostSnapshot LocalOnlySnapshot()
        {
            return localOnlySnapshot;
        }
        public static HostSnapshot ForSession(HostSnapshot previous, uint oldChild, uint newChild)
        {
            return ForSession(previous, oldChild, newChild, false);
        }
        public static HostSnapshot ForSession(HostSnapshot previous, uint oldChild, uint newChild, bool localOnly)
        {
            if (localOnly) return LocalOnlySnapshot();
            if (newChild == 0) return oldChild == 0 ? previous : new HostSnapshot(HostState.Waiting, "Attach the Annex desktop to check or start its streaming host.", 0);
            if (oldChild != newChild) return new HostSnapshot(HostState.Checking, "Checking the host in the attached Annex desktop...", 0);
            return previous;
        }
        public static HostSnapshot DiscoverySnapshot(HostDiscoveryResult found, bool attached) {
            if (found.Installations.Length == 0) {
                if (found.Diagnostics.Length != 0) return new HostSnapshot(HostState.Unknown, "Host discovery could not finish or verify an installation. Refresh or Browse to the host EXE. You can still start and use the Annex desktop.", 0);
                return new HostSnapshot(HostState.Missing, "No streaming host detected. Install Sunshine (the portable zip works) or Apollo to stream; you can still start and use the Annex desktop.", 0);
            }
            if (!found.Installations.Any(HostSelection.Usable))
                return new HostSnapshot(HostState.Missing, "No host for the Annex desktop yet. VibePollo is your main host and can't run a second copy here. Install Sunshine (the portable zip works); your main host stays as it is.", 0);
            return new HostSnapshot(attached ? HostState.Checking : HostState.Waiting, attached ? "Choose the host to use in the Annex desktop." : "A streaming host was detected. Start the Annex desktop to choose and run its separate instance.", 0);
        }
        public static string SettingsFeedback(bool copied) { return copied ? "Host web UI URL copied. Paste it into a browser on your normal desktop." : "Browser requested. If nothing opens, copy the Host web UI URL into your browser."; }
        public static bool CanStartHost(HostSnapshot status, bool connected)
        {
            return connected && HostConfiguration.IsValidPort(status.BasePort) && (status.State == HostState.Stopped || status.State == HostState.Error);
        }
        public static string SettingsUrl(HostSnapshot status)
        {
            return status.State == HostState.Running && HostConfiguration.IsValidPort(status.BasePort) ? "https://127.0.0.1:" + (status.BasePort + 1).ToString(CultureInfo.InvariantCulture) + "/" : null;
        }
        public static string PairingInstructions(string computerName, HostSnapshot status)
        { return PairingInstructions(computerName, status, "Sunshine"); }
        public static string PairingInstructions(string computerName, HostSnapshot status, string hostName)
        {
            string url = SettingsUrl(status);
            if (url == null) return ("Start the Annex desktop and " + hostName + " first, or wait for startup to finish. Resolve any setup or helper error shown above.\n\nPairing uses a browser on your normal desktop; a browser inside the Annex desktop is not required.").Replace("\n", Environment.NewLine);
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

        public bool ShouldStart(uint session, HostState state, bool connected)
        { return ShouldStart(session, "legacy", state, connected); }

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
            child = session;
            selection = selected;
            handled = true;
        }
    }

    static class RdpInputSettings
    {
        public static string Apply(dynamic client) { return Apply(client, true); }

        // 1 = Windows key shortcuts (Win, Alt+Tab, Win+D, Win+Shift+S) route to Annex whenever the
        // RDP control has focus (Takeover mode); 0 = keep them on the local host (View-Only mode).
        // Setting 1 before Connect initializes MsRdpClient10's keyboard hook so toggling 0 <-> 1 works live.
        public static string Apply(dynamic client, bool remoteShortcuts) {
            try { client.SecuredSettings2.KeyboardHookMode = remoteShortcuts ? 1 : 0; return null; }
            catch (Exception ex) { return HostInstallation.Limit("Remote keyboard routing could not be set. " + ex.Message, 512); }
        }

        public static void Connect(dynamic client, Action<string> report) { string diagnostic = Apply(client, true); if (diagnostic != null) report(diagnostic); client.Connect(); }
    }

    sealed class SessionRequestGate
    {
        uint child;
        bool connected;
        bool closed;
        string selection;
        public int Generation { get; private set; }
        public void Update(uint session, bool attached)
        {
            if (child != session || connected != attached) { child = session; connected = attached; Generation++; }
        }
        public bool Accepts(int generation, uint session) { return !closed && connected && session == child && generation == Generation; }
        public void Select(string identity) { if (selection != identity) { selection = identity; Generation++; } }
        public void Close() { closed = true; Generation++; }
    }

    // A modal dialog pumps timer events. Its approval belongs to the connection that
    // opened it, even if Windows later reuses the same numeric child-session ID.
    sealed class SessionConfirmation
    {
        readonly SessionRequestGate gate;
        readonly int generation;
        public uint Child { get; private set; }
        public SessionConfirmation(SessionRequestGate gate, uint child)
        {
            this.gate = gate; generation = gate.Generation; Child = child;
        }
        public bool CanProceed(uint currentChild) { return currentChild == Child && gate.Accepts(generation, Child); }
    }

    enum PhaseKind
    {
        SetupRequired,
        Idle,
        Prompting,
        Connecting,
        Connected,
        Canceling,
        Reconnecting,
        SigningOut,
        Exiting
    }

    // Closed sum type for the desktop connection lifecycle. Phase-specific data lives
    // strictly on the variant where it is valid, making illegal flag combinations unrepresentable.
    abstract class SessionPhase
    {
        public readonly PhaseKind Kind;
        private SessionPhase(PhaseKind kind) { Kind = kind; }

        public static readonly SessionPhase SetupRequired = new Marker(PhaseKind.SetupRequired);
        public static readonly SessionPhase Idle = new Marker(PhaseKind.Idle);
        public static readonly SessionPhase Prompting = new Marker(PhaseKind.Prompting);
        public static readonly SessionPhase Canceling = new Marker(PhaseKind.Canceling);
        public static readonly SessionPhase Exiting = new Marker(PhaseKind.Exiting);

        public bool IsEnding { get { return Kind == PhaseKind.SigningOut || Kind == PhaseKind.Exiting; } }
        public bool CanConnect { get { return Kind == PhaseKind.Idle || Kind == PhaseKind.Reconnecting; } }

        sealed class Marker : SessionPhase
        {
            public Marker(PhaseKind kind) : base(kind) { }
        }

        public sealed class Connecting : SessionPhase
        {
            public readonly long StartedAt;
            public readonly bool PasswordUnverified;
            public readonly bool ReclaimedOrphan;
            public bool SawRdpProgress;
            public Connecting(long startedAt, bool passwordUnverified, bool reclaimedOrphan)
                : base(PhaseKind.Connecting)
            {
                StartedAt = startedAt;
                PasswordUnverified = passwordUnverified;
                ReclaimedOrphan = reclaimedOrphan;
            }
        }

        public sealed class Connected : SessionPhase
        {
            public readonly long ConnectedAt;
            public uint Child;
            public long ChildSince;
            public long LastBackdropAt;
            public uint SyncedNoneChild;
            public bool ViewerShown;
            public Connected(long connectedAt) : base(PhaseKind.Connected) { ConnectedAt = connectedAt; ChildSince = connectedAt; }
        }

        public sealed class Reconnecting : SessionPhase
        {
            public readonly bool UserInitiated;
            public readonly long ReadyAt;
            public readonly bool ReclaimedOrphan;
            public Reconnecting(bool userInitiated, long readyAt, bool reclaimedOrphan)
                : base(PhaseKind.Reconnecting)
            {
                UserInitiated = userInitiated;
                ReadyAt = readyAt;
                ReclaimedOrphan = reclaimedOrphan;
            }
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

        private AgentOperation(AgentOpKind kind, AgentRequest request, bool quiet)
        {
            Kind = kind;
            Request = request;
            Quiet = quiet;
        }

        public static AgentOperation Host(AgentRequest request, bool quiet)
        { return new AgentOperation(AgentOpKind.Host, request, quiet); }

        public static AgentOperation QuickAppsRefresh()
        { return new AgentOperation(AgentOpKind.QuickAppsRefresh, new AgentRequest { Command = "LIST_APPS" }, true); }

        public static AgentOperation QuickAppLaunch(string appId)
        { return new AgentOperation(AgentOpKind.QuickAppLaunch, new AgentRequest { Command = "LAUNCH_APP", AppId = appId }, false); }

        public static AgentOperation AppPicker(AgentRequest request)
        { return new AgentOperation(AgentOpKind.AppPicker, request, false); }
    }

    // Serializes agent pipe requests while preserving each caller's operation kind so
    // queued Quick App launches/refreshes are never misrouted into host discovery handling.
    sealed class AgentRpcQueue
    {
        AgentOperation active;
        AgentOperation queued;
        bool pendingAutoStart;

        public bool IsBusy { get { return active != null; } }
        public bool PendingAutoStart { get { return pendingAutoStart; } }

        public bool TryBegin(AgentOperation op)
        {
            if (op == null) throw new ArgumentNullException(nameof(op));
            if (active == null) { active = op; return true; }
            // Never overwrite an already-queued explicit user action with a quiet poll/refresh.
            if (!op.Quiet || (queued == null && op.Kind == AgentOpKind.QuickAppsRefresh))
                queued = op;
            return false;
        }

        public void DeferAutoStart() { pendingAutoStart = true; }
        public bool TakeAutoStart() { bool v = pendingAutoStart; pendingAutoStart = false; return v; }

        public AgentOperation Finish()
        {
            active = null;
            AgentOperation next = queued;
            queued = null;
            return next;
        }

        public void ClearPending()
        {
            queued = null;
            pendingAutoStart = false;
        }
    }
}
