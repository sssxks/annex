using System;
using System.Windows.Forms;
using Annex.Platform;
using Annex.Core;
using Annex.Hud;
using Annex.App;

public static class LauncherTests
{
    static Button FindButton(Control parent, string name)
    {
        foreach (Control control in parent.Controls) {
            var button = control as Button;
            if (button != null && button.AccessibleName == name) return button;
            var found = FindButton(control, name); if (found != null) return found;
        }
        var form = parent as Form;
        if (form != null) {
            foreach (Form owned in form.OwnedForms) {
                var found = FindButton(owned, name);
                if (found != null) return found;
            }
        }
        return null;
    }
    static void Assert(bool value, string message) { if (!value) throw new Exception(message); }
    static LauncherWindow CreateWithSunshine(HostState state = HostState.Waiting, bool connected = false, int port = 48989)
    {
        string sunId = new string('a', 64);
        var form = new LauncherWindow();
        if (connected) form.SetSession("Connected", "test", true, true);
        form.SetDiscovery(new AgentReply {
            SelectionId = sunId,
            Hosts = new[] { new AgentHost { Id = sunId, Name = "Sunshine", Path = @"C:\Annex\Hosts\Sunshine\sunshine.exe", Version = "2026.1" } },
            Status = new HostSnapshot(state, state.ToString(), state == HostState.Unavailable || state == HostState.Checking ? 0 : port)
        });
        return form;
    }
    static TextBox FindField(Control parent, string name)
    {
        foreach (Control control in parent.Controls) {
            var field = control as TextBox;
            if (field != null && field.AccessibleName == name) return field;
            var found = FindField(control, name); if (found != null) return found;
        }
        var form = parent as Form;
        if (form != null) {
            foreach (Form owned in form.OwnedForms) {
                var found = FindField(owned, name);
                if (found != null) return found;
            }
        }
        return null;
    }
    static PairingSteps FindSteps(Control parent)
    {
        foreach (Control control in parent.Controls) {
            var steps = control as PairingSteps; if (steps != null) return steps;
            var found = FindSteps(control); if (found != null) return found;
        }
        var form = parent as Form;
        if (form != null) {
            foreach (Form owned in form.OwnedForms) {
                var found = FindSteps(owned);
                if (found != null) return found;
            }
        }
        return null;
    }
    static bool HasText(Control parent, string text)
    {
        if (parent.Text == text) return true;
        foreach (Control control in parent.Controls) if (HasText(control, text)) return true;
        var form = parent as Form;
        if (form != null) {
            foreach (Form owned in form.OwnedForms) if (HasText(owned, text)) return true;
        }
        return false;
    }
    public static void Run(Action<string, Action> check)
    {
        check("disconnected polling preserves local discovery until the session changes", delegate {
            foreach (HostState state in new[] { HostState.Missing, HostState.Unknown, HostState.Waiting }) {
                var discovery = new HostSnapshot(state, "local discovery result", 0);
                Assert(Object.ReferenceEquals(discovery, LauncherPolicy.ForSession(discovery, 0, 0)), "poll erased local discovery");
            }
            Assert(LauncherPolicy.ForSession(new HostSnapshot(HostState.Running, "old child", 48989), 7, 0).State == HostState.Waiting, "disconnect kept stale child state");
        });
        check("preconnect discovery distinguishes failed scan and clean host absence", delegate {
            var failed = new HostDiscoveryResult { Installations = Array.Empty<HostInstallation>(), Diagnostics = new[] { "inspection denied" } };
            Assert(LauncherPolicy.DiscoverySnapshot(failed, false).State == HostState.Unknown, "failed scan appears absent");
            failed.Diagnostics = Array.Empty<string>(); Assert(LauncherPolicy.DiscoverySnapshot(failed, false).State == HostState.Missing, "clean empty scan not reported");
        });
        check("no host and discovery errors leave a configured desktop available", delegate {
            using (var form = new LauncherWindow()) {
                form.SetSession("Ready", "", false, true);
                form.SetDiscovery(new AgentReply { Status = new HostSnapshot(HostState.Missing, "No streaming host detected.", 0), Diagnostic = "One registry view was inaccessible." });
                Assert(FindButton(form, "Start desktop").Enabled && HasText(form, "No host detected"), "host absence blocked desktop");
                Assert(!FindButton(form, "Start host").Enabled, "missing selection can start");
                form.SetDiscovery(new AgentReply { Status = new HostSnapshot(HostState.Unavailable, "Upgrade helper", 0) });
                Assert(HasText(form, "Helper unavailable") && !HasText(form, "No host detected"), "missing helper mislabeled missing host");
            }
        });
        check("selected host changes native action names and stale actions are disabled", delegate {
            using (var form = new LauncherWindow()) {
                form.SetSession("Connected", "", true, true); string id = new string('a', 64);
                form.SetDiscovery(new AgentReply { SelectionId = id, Hosts = new[] { new AgentHost { Id = id, Name = "Apollo", Path = @"C:\long folder 日本語\sunshine.exe", Version = "0.4" } }, Status = new HostSnapshot(HostState.Stopped, "off", 48989) });
                Assert(FindButton(form, "Start Apollo").Enabled && HasText(form, "Apollo is off"), "selection not represented");
                Assert(FindButton(form, "Open app").Enabled, "child app launcher unavailable");
                form.SetSession("Disconnected", "", false, true); Assert(!FindButton(form, "Start Apollo").Enabled && !FindButton(form, "Open app").Enabled, "stale child actions enabled");
            }
        });
        check("new host selection auto-starts once while a repeated status does not", delegate {
            var policy = new HostAutoStartPolicy(); Assert(policy.ShouldStart(7, "first", HostState.Stopped, true), "first host did not auto-start");
            Assert(!policy.ShouldStart(7, "first", HostState.Stopped, true), "auto-start repeated"); Assert(policy.ShouldStart(7, "second", HostState.Stopped, true), "new host did not auto-start");
            Assert(!policy.ShouldStart(7, HostSelection.NoneId, HostState.Stopped, true), "none selection auto-started");
        });
        check("selected host primary action stays visible at the minimum window size", delegate {
            using (var form = new LauncherWindow()) {
                string first = new string('a', 64); form.SetSession("Connected", "The child desktop is attached. You can keep using your physical desktop.", true, true);
                form.SetDiscovery(new AgentReply { SelectionId = first, Hosts = new[] { new AgentHost { Id = first, Name = "Apollo", Path = @"C:\A long installed host folder\sunshine.exe", Version = "0.4" }, new AgentHost { Id = new string('b', 64), Name = "Sunshine", Path = @"C:\Other host\sunshine.exe", Version = "2026.1" } }, Status = new HostSnapshot(HostState.Stopped, "The child host is off. Start it to make this desktop available to your client.", 48989) });
                form.ShowInTaskbar = false; form.StartPosition = FormStartPosition.Manual; form.Location = new System.Drawing.Point(-20000, -20000); form.Size = form.MinimumSize; form.Show(); Application.DoEvents();
                FindButton(form, "Streaming host").PerformClick(); Application.DoEvents();
                var start = FindButton(form, "Start Apollo");
                Assert(start != null && start.Enabled && form.ClientSize.Width >= 384 && form.ClientSize.Height >= 216, "primary host action unavailable at minimum PiP size");
                form.Close();
            }
        });
        check("RDP input routing is set before every connection and failures are reported", delegate {
            var fake = new InputClient(); string diagnostic = null;
            RdpInputSettings.Connect(fake, text => diagnostic = text); RdpInputSettings.Connect(fake, text => diagnostic = text);
            Assert(fake.Connections == 2 && fake.SecuredSettings2.KeyboardHookMode == 0 && diagnostic == null, "remote routing not applied before reconnect: " + diagnostic);
            RdpInputSettings.Connect(new UnsupportedInputClient(), text => diagnostic = text); Assert(diagnostic != null && diagnostic.Length <= 512, "unsupported input property hidden");
        });
        check("stopped host auto-starts once and does not loop on repeated polls", delegate {
            var policy = new HostAutoStartPolicy();
            Assert(policy.ShouldStart(7, HostState.Stopped, true), "initial stopped auto-start missing");
            for (int i = 0; i < 10; i++) Assert(!policy.ShouldStart(7, HostState.Stopped, true), "timer repeated auto-start");
        });
        check("auto-start waits for a connected viewer", delegate {
            var policy = new HostAutoStartPolicy();
            Assert(!policy.ShouldStart(7, HostState.Stopped, false), "auto-start before viewer attached");
            Assert(policy.ShouldStart(7, HostState.Stopped, true), "connection did not permit auto-start");
        });
        check("stopping an already running host does not immediately auto-restart it", delegate {
            var policy = new HostAutoStartPolicy();
            Assert(!policy.ShouldStart(7, "apollo", HostState.Running, true), "running host auto-started");
            Assert(!policy.ShouldStart(7, "apollo", HostState.Stopped, true), "stopped host after running auto-restarted");
            Assert(policy.ShouldStart(7, "sunshine", HostState.Stopped, true), "switching to another stopped host did not auto-start");
        });
        check("Suppress prevents auto-start for the current session and selection", delegate {
            var policy = new HostAutoStartPolicy();
            policy.Suppress(7, "apollo");
            Assert(!policy.ShouldStart(7, "apollo", HostState.Stopped, true), "suppressed host still auto-started");
            Assert(policy.ShouldStart(8, "apollo", HostState.Stopped, true), "new session inherited suppression");
        });
        check("different child gets an independent auto-start", delegate {
            var policy = new HostAutoStartPolicy(); policy.ShouldStart(7, HostState.Stopped, true);
            Assert(policy.ShouldStart(8, HostState.Stopped, true), "new session inherited old auto-start state");
        });
        check("uncertain and missing hosts never offer start", delegate {
            foreach (HostState state in new[] { HostState.Waiting, HostState.Checking, HostState.Unknown, HostState.Unavailable, HostState.Missing, HostState.Starting, HostState.Running }) {
                Assert(!LauncherPolicy.CanStartHost(new HostSnapshot(state, "", 48989), true), "unsafe start offered for " + state);
                Assert(!new HostAutoStartPolicy().ShouldStart(7, state, true), "unsafe automatic start for " + state);
            }
        });
        check("start requires connection and a validated configuration port", delegate {
            Assert(LauncherPolicy.CanStartHost(new HostSnapshot(HostState.Stopped, "", 48989), true), "stopped host cannot start");
            Assert(LauncherPolicy.CanStartHost(new HostSnapshot(HostState.Error, "", 48989), true), "retry disabled");
            Assert(!LauncherPolicy.CanStartHost(new HostSnapshot(HostState.Stopped, "", 48989), false), "start without viewer");
            Assert(!LauncherPolicy.CanStartHost(new HostSnapshot(HostState.Error, "", 0), true), "invalid config can start");
        });
        check("settings URL is only validated loopback for a running host", delegate {
            Assert(LauncherPolicy.SettingsUrl(new HostSnapshot(HostState.Running, "", 48989)) == "https://127.0.0.1:48990/", "wrong web UI URL");
            Assert(LauncherPolicy.SettingsUrl(new HostSnapshot(HostState.Stopped, "", 48989)) == null, "stopped host web UI offered");
            Assert(LauncherPolicy.SettingsUrl(new HostSnapshot(HostState.Running, "", 65535)) == null, "invalid web UI URL offered");
        });
        check("child change rejects old asynchronous responses", delegate {
            var gate = new SessionRequestGate(); gate.Update(7, true); int token = gate.Generation;
            Assert(gate.Accepts(token, 7), "current response rejected");
            gate.Update(8, true); Assert(!gate.Accepts(token, 7), "old child response accepted");
        });
        check("disconnect and reconnect reject even a reused session response", delegate {
            var gate = new SessionRequestGate(); gate.Update(7, true); int token = gate.Generation;
            gate.Update(7, false); gate.Update(7, true);
            Assert(!gate.Accepts(token, 7), "stale response survived disconnect");
        });
        check("closed window rejects pending work", delegate {
            var gate = new SessionRequestGate(); gate.Update(7, true); int token = gate.Generation; gate.Close();
            Assert(!gate.Accepts(token, 7), "closed window accepted response");
        });
        check("confirmation expires after disconnect even when the child ID is reused", delegate {
            var gate = new SessionRequestGate(); gate.Update(7, true);
            var confirmation = new SessionConfirmation(gate, 7);
            Assert(confirmation.CanProceed(7), "unchanged connected child refused");
            gate.Update(0, false); gate.Update(7, true);
            Assert(!confirmation.CanProceed(7), "old confirmation authorized a new connection generation");
        });
        check("confirmation rejects replacement children and closing windows", delegate {
            var gate = new SessionRequestGate(); gate.Update(7, true);
            var confirmation = new SessionConfirmation(gate, 7);
            gate.Update(8, true);
            Assert(!confirmation.CanProceed(8), "confirmation followed replacement child");
            var next = new SessionConfirmation(gate, 8); gate.Close();
            Assert(!next.CanProceed(8), "closed window retained approval");
        });
        check("confirmed sign-out refuses a replacement at the native boundary", delegate {
            uint actual = 8, target = 0;
            var controller = new ChildSessionController(() => actual, id => target = id);
            bool refused = false;
            try { controller.EndConfirmedSession(7, 1, 1); }
            catch (InvalidOperationException) { refused = true; }
            Assert(refused && target == 0, "a replacement child was signed out");
            actual = 7; controller.EndConfirmedSession(7, 1, 1);
            Assert(target == 7, "approved unchanged child was not signed out");
        });
        check("new child shows checking while routine host polls preserve their snapshot", delegate {
            var previous = new HostSnapshot(HostState.Running, "running", 48989);
            var checking = LauncherPolicy.ForSession(previous, 7, 8);
            Assert(checking.State == HostState.Checking && checking.BasePort == 0, "new child inherited old host status");
            Assert(Object.ReferenceEquals(previous, LauncherPolicy.ForSession(previous, 7, 7)), "routine check flickers");
            Assert(LauncherPolicy.ForSession(previous, 7, 0).State == HostState.Waiting, "disconnect retains host status");
        });
        check("native window distinguishes checking from waiting", delegate {
            using (var form = CreateWithSunshine(HostState.Checking)) {
                Assert(HasText(form, "Checking Sunshine"), "checking is labelled waiting");
            }
        });
        check("native controls revoke host actions on disconnect", delegate {
            using (var form = CreateWithSunshine(HostState.Running, connected: true)) {
                Button settings = FindButton(form, "Open Sunshine settings");
                Assert(settings != null && settings.Enabled, "running settings action missing");
                form.SetSession("Disconnected", "test", false, true);
                Assert(!settings.Enabled, "disconnected window still offers host settings");
                form.SetHost(new HostSnapshot(HostState.Stopped, "off", 48989));
                Assert(!FindButton(form, "Start Sunshine").Enabled, "disconnected window offers host start");
            }
        });
        check("pairing guide distinguishes host browser from client PIN", delegate {
            string guide = LauncherPolicy.PairingInstructions("gaming-pc", new HostSnapshot(HostState.Running, "running", 50000));
            Assert(guide.Contains("normal desktop") && guide.Contains("https://127.0.0.1:50001/"), "host browser instructions missing");
            Assert(guide.Contains("gaming-pc:50000") && guide.Contains("PIN") && guide.Contains("Moonlight"), "client pairing steps missing");
        });
        check("pairing guide never invents an address for invalid settings", delegate {
            string guide = LauncherPolicy.PairingInstructions("gaming-pc", new HostSnapshot(HostState.Missing, "missing", 0));
            Assert(!guide.Contains("https://") && !guide.Contains("gaming-pc:0"), "invalid address was offered");
            Assert(guide.Contains("Start") && guide.Contains("Sunshine"), "recovery instructions missing");
        });
        check("native window exposes the settings URL without needing a browser launch", delegate {
            using (var form = CreateWithSunshine(HostState.Running, connected: true, port: 50000)) {
                var field = FindField(form, "Sunshine web UI URL");
                Assert(field != null && field.ReadOnly && field.Text == "https://127.0.0.1:50001/", "manual browser fallback missing");
                Assert(FindButton(form, "Copy settings URL").Enabled, "settings URL cannot be copied");
                form.SetSession("Disconnected", "test", false, true);
                Assert(!FindButton(form, "Copy settings URL").Enabled, "stale child URL is offered");
            }
        });
        check("unavailable host disables both address copy actions", delegate {
            using (var form = CreateWithSunshine(HostState.Unavailable)) {
                Assert(!FindButton(form, "Copy address").Enabled, "unknown pairing address looks copyable");
                var copy = FindButton(form, "Copy settings URL");
                Assert(copy != null && !copy.Enabled, "unknown settings URL looks copyable");
            }
        });
        check("native desktop action exposes its current accessible name", delegate {
            using (var form = new LauncherWindow()) {
                form.SetSession("Connected", "test", true, true);
                Assert(FindButton(form, "Show desktop") != null, "screen reader still calls the connected action Start desktop");
            }
        });
        check("expanded pairing steps stay readable without crowding out the desktop", delegate {
            using (var form = CreateWithSunshine(HostState.Running, connected: true)) {
                form.ShowInTaskbar = false; form.StartPosition = FormStartPosition.Manual; form.Location = new System.Drawing.Point(-20000, -20000);
                form.Show(); Application.DoEvents();
                FindButton(form, "Streaming host").PerformClick(); Application.DoEvents();
                FindButton(form, "Show pairing steps").PerformClick(); Application.DoEvents();
                var guide = FindSteps(form);
                Assert(guide.Visible && guide.Steps.Length == 4 && guide.Height >= 100, "steps collapsed: height=" + guide.Height);
                Assert(guide.Height <= 320, "expanded steps exceed their height budget: " + guide.Height);
                var workspace = form.Controls.Find("DesktopWorkspace", true)[0];
                Assert(workspace.ClientSize == form.ClientSize, "popover crowded out the 16:9 desktop stage");
                form.Size = form.MinimumSize; Application.DoEvents();
                Assert(workspace.ClientSize == form.ClientSize, "minimum PiP size lost full-bleed desktop stage");
                var copy = FindButton(form, "Copy settings URL");
                Assert(copy != null && copy.Enabled, "settings copy action unavailable");
                form.Close();
            }
        });
        check("native pairing steps retain separate Windows paragraphs", delegate {
            using (var form = CreateWithSunshine(HostState.Running, connected: true)) {
                var steps = FindSteps(form);
                Assert(steps.Text.Contains("\r\n\r\n2.") && steps.Text.Contains("\r\n\r\n4.") && steps.AccessibleDescription == steps.Text, "accessible pairing text merges the numbered steps");
                Assert(steps.Steps.Length == 4 && !steps.Steps[1].StartsWith("2.", StringComparison.Ordinal), "steps were not split into numbered cards");
            }
        });
        check("RdpBox EnsureOcx creates non-null ActiveX instance and fills workspace on reveal without manual resize", delegate {
            using (var form = new LauncherWindow())
            using (var rdp = new RdpBox()) {
                form.ShowInTaskbar = false;
                form.StartPosition = FormStartPosition.Manual;
                form.Location = new System.Drawing.Point(-20000, -20000);
                form.Show();
                Application.DoEvents();
                form.AttachViewer(rdp);
                object ocx = rdp.EnsureOcx();
                Assert(ocx != null && rdp.Ocx != null, "EnsureOcx left Ocx null");
                var workspace = form.Controls.Find("DesktopWorkspace", true)[0];
                Assert(rdp.Size == workspace.ClientSize, "EnsureOcx collapsed RdpBox to " + rdp.Size + " instead of " + workspace.ClientSize);
                form.RevealViewer();
                Application.DoEvents();
                Assert(rdp.Visible && rdp.Size == workspace.ClientSize, "RevealViewer did not keep RdpBox filling workspace: " + rdp.Size + " vs " + workspace.ClientSize);
                using (var snap = new System.Drawing.Bitmap(Math.Max(1, rdp.Width), Math.Max(1, rdp.Height))) {
                    using (var g = System.Drawing.Graphics.FromImage(snap)) {
                        IntPtr hdc = g.GetHdc();
                        try { Win32.PrintWindow(rdp.Handle, hdc, 2); }
                        finally { g.ReleaseHdc(hdc); }
                    }
                    System.Drawing.Color mid = snap.GetPixel(snap.Width / 2, snap.Height / 2);
                    Assert(mid.R < 40 && mid.G < 40 && mid.B < 40, "RdpBox flashed bright color on reveal: " + mid);
                }
                Assert(!rdp.NativeInputEnabled, "RdpBox native Win32 HWND remained enabled in View-Only mode");
                form.SetSession("Connected", "", true, true);
                form.SetInputMode(ViewerInputMode.Takeover);
                Assert(rdp.NativeInputEnabled, "RdpBox native Win32 HWND stayed disabled in Takeover mode");
                form.SetInputMode(ViewerInputMode.ViewOnly);
                Assert(!rdp.NativeInputEnabled, "RdpBox native Win32 HWND stayed enabled after Release");
                form.DetachViewer(rdp);
                form.Close();
            }
        });
        check("LauncherWindow scales initial bounds and minimum size with DPI", delegate {
            using (var form = new LauncherWindow()) {
                float s = Theme.Scale(form);
                Assert(form.MinimumSize.Width >= (int)Math.Round(384 * s) && form.MinimumSize.Height >= (int)Math.Round(216 * s),
                    "MinimumSize not scaled for DPI " + s + ": " + form.MinimumSize);
                Assert(form.ClientSize.Width >= form.MinimumSize.Width && form.ClientSize.Height >= form.MinimumSize.Height,
                    "ClientSize smaller than MinimumSize: " + form.ClientSize);
            }
        });
        check("orphaned session enables End session action while disconnected", delegate {
            using (var form = new LauncherWindow()) {
                form.SetSession("Not connected", "", false, true);
                Button end = FindButton(form, "End session...");
                Assert(end != null && !end.Enabled, "End session enabled with no session");
                form.SetOrphanedSession(true);
                Assert(end.Enabled, "End session remained disabled when orphaned session exists");
                form.SetOrphanedSession(false);
                Assert(!end.Enabled, "End session remained enabled after orphan cleared");
            }
        });
        check("ParkToTray keeps viewer unminimized and visible with intact workspace bounds", delegate {
            using (var form = new LauncherWindow())
            using (var dummy = new Panel()) {
                form.ShowInTaskbar = false;
                form.StartPosition = FormStartPosition.Manual;
                form.Bounds = new System.Drawing.Rectangle(120, 140, 960, 680);
                form.AttachViewer(dummy);
                form.RevealViewer();
                form.Show();
                Application.DoEvents();
                System.Drawing.Size beforeSize = dummy.ClientSize;
                form.ParkToTray();
                Assert(form.ParkedInTray, "ParkedInTray flag not set");
                Assert(form.WindowState == FormWindowState.Normal, "ParkToTray entered Minimized state");
                Assert(form.Visible && dummy.Visible, "ParkToTray hid control hierarchy");
                Assert(dummy.ClientSize == beforeSize && beforeSize.Width > 200, "ParkToTray collapsed viewer size");
                Assert(form.Left <= -15000, "ParkToTray did not move window off-screen");
                form.RestoreFromTray();
                Assert(!form.ParkedInTray && form.Left == 120 && form.Top == 140, "RestoreFromTray did not restore bounds");
                form.Close();
            }
        });
        check("Takeover input shield defaults to ViewOnly and auto-disarms on release disconnect and park", delegate {
            using (var form = new LauncherWindow())
            using (var viewer = new Panel()) {
                form.ShowInTaskbar = false;
                form.StartPosition = FormStartPosition.Manual;
                form.Location = new System.Drawing.Point(-20000, -20000);
                form.AttachViewer(viewer);
                form.Show();
                Application.DoEvents();
                Assert(form.InputMode == ViewerInputMode.ViewOnly && !viewer.Enabled, "viewer accepted input before connection");
                form.SetInputMode(ViewerInputMode.Takeover);
                Assert(form.InputMode == ViewerInputMode.ViewOnly && !viewer.Enabled, "Takeover armed while disconnected");
                form.SetSession("Connected", "", true, true);
                form.RevealViewer();
                Assert(form.InputMode == ViewerInputMode.ViewOnly && !viewer.Enabled, "connected session did not start in ViewOnly");
                FindButton(form, "Takeover").PerformClick();
                Assert(form.InputMode == ViewerInputMode.Takeover && viewer.Enabled, "Takeover click did not enable viewer input");
                Assert(FindButton(form, "Release") != null, "dock did not switch primary button to Release");
                FindButton(form, "Release").PerformClick();
                Assert(form.InputMode == ViewerInputMode.ViewOnly && !viewer.Enabled, "Release click left viewer input enabled");
                form.SetInputMode(ViewerInputMode.Takeover);
                form.SetSession("Reconnecting...", "", false, true);
                Assert(form.InputMode == ViewerInputMode.ViewOnly && !viewer.Enabled, "disconnect left Takeover armed");
                form.SetSession("Connected", "", true, true);
                form.SetInputMode(ViewerInputMode.Takeover);
                form.ToggleFullscreen();
                Assert(form.InputMode == ViewerInputMode.Takeover && viewer.Enabled, "entering fullscreen lost Takeover");
                form.ToggleFullscreen();
                Assert(form.InputMode == ViewerInputMode.Takeover && viewer.Enabled, "exiting fullscreen lost Takeover");
                form.ParkToTray();
                Assert(form.InputMode == ViewerInputMode.Takeover && !viewer.Enabled, "ParkToTray should preserve Takeover while suspending viewer input");
                form.RestoreFromTray();
                Assert(form.InputMode == ViewerInputMode.Takeover && viewer.Enabled, "RestoreFromTray did not resume Takeover input");
                form.Close();
            }
        });
        check("Fullscreen toggle preserves Form and viewer HWNDs without RecreateHandle or stage shift", delegate {
            using (var form = new LauncherWindow())
            using (var viewer = new Panel()) {
                form.ShowInTaskbar = false;
                form.StartPosition = FormStartPosition.Manual;
                var initial = new System.Drawing.Rectangle(140, 160, 960, 540);
                form.Bounds = initial;
                form.AttachViewer(viewer);
                form.RevealViewer();
                form.Show();
                Application.DoEvents();
                IntPtr formHwnd = form.Handle;
                IntPtr viewerHwnd = viewer.Handle;
                form.ToggleFullscreen();
                Assert(form.IsFullscreen && form.Handle == formHwnd && viewer.Handle == viewerHwnd, "entering fullscreen recreated HWND");
                Assert(viewer.ClientSize == form.ClientSize, "viewer did not fill fullscreen stage");
                form.ToggleFullscreen();
                Assert(!form.IsFullscreen && form.Handle == formHwnd && viewer.Handle == viewerHwnd, "exiting fullscreen recreated HWND");
                Assert(form.Bounds == initial, "exiting fullscreen did not restore PiP bounds");
                form.Close();
            }
        });
        check("none host mode hides streaming clutter while keeping local desktop and app launcher active", delegate {
            using (var form = new LauncherWindow()) {
                form.SetSession("Connected", "", true, true);
                string apolloId = new string('a', 64);
                form.SetDiscovery(new AgentReply {
                    SelectionId = HostSelection.NoneId,
                    Hosts = new[] { new AgentHost { Id = apolloId, Name = "Apollo", Path = @"C:\Program Files\Apollo\sunshine.exe", Version = "0.4" } },
                    Status = LauncherPolicy.LocalOnlySnapshot()
                });
                Assert(form.LocalOnlyHost && HasText(form, "Local desktop only"), "none host posture not shown");
                Assert(!FindButton(form, "Start host").Visible && !FindButton(form, "Copy address").Enabled, "host actions remained active in none mode");
                Assert(FindButton(form, "Open app").Enabled && FindButton(form, "Takeover").Enabled, "none host disabled local desktop actions");
            }
        });
        check("display resolution preset formatting preserves custom DPI scale", delegate {
            DisplaySettings scaled = DisplaySettings.Parse("1920x1080x150").WithResolution(1280, 720);
            Assert(scaled.Format() == "1280x720x150" && Math.Abs(scaled.AspectRatio - (16.0 / 9.0)) < 0.001, "scale or aspect ratio lost");
            DisplaySettings plain = DisplaySettings.Parse("1920x1080").WithResolution(2560, 1440);
            Assert(plain.Format() == "2560x1440", "plain resolution format wrong");
        });
        check("unified top pill dock handles setup, disconnected, booting, connected, and fullscreen popovers", delegate {
            using (var form = new LauncherWindow()) {
                form.SetSession("Setup required", "", false, false);
                Assert(!form.DockShowsPrimary && !form.DockInBootMode, "setup stage showed duplicate dock primary");

                form.SetSession("Not connected", "", false, true);
                Assert(!form.DockShowsPrimary && !form.DockInBootMode, "disconnected stage showed duplicate dock primary");

                form.SetSession("Connecting...", "", false, true);
                Assert(form.DockInBootMode && !form.DockShowsPrimary, "booting stage did not switch dock to boot cancel mode");

                form.SetSession("Connected", "", true, true);
                Assert(form.DockShowsPrimary && !form.DockInBootMode, "connected dock hid primary Takeover button");

                // Verify top pill dock and downward session popover work identically in fullscreen.
                form.ShowInTaskbar = false;
                form.StartPosition = FormStartPosition.Manual;
                form.Location = new System.Drawing.Point(80, 80);
                form.Show();
                Application.DoEvents();
                form.SetFullscreen(true);
                FindButton(form, "Session").PerformClick();
                Application.DoEvents();
                Assert(form.IsFullscreen && form.PillDockVisible && form.MorePopoverVisible,
                    "fullscreen did not show unified top pill dock and session popover");
                Assert(form.PillDockBounds.Top < form.Top + form.Height / 4,
                    "pill dock is not positioned at top: " + form.PillDockBounds);
                Assert(form.MorePopoverBounds.Top >= form.PillDockBounds.Bottom,
                    "session popover did not open below top pill dock: dock=" + form.PillDockBounds + " pop=" + form.MorePopoverBounds);
                form.SetFullscreen(false);
                form.Close();
            }
        });
        check("clicking Guest resolution twice keeps the same submenu open", delegate {
            using (var form = new LauncherWindow()) {
                form.ShowInTaskbar = false;
                form.SetSession("Connected", "", true, true);
                form.Show();
                FindButton(form, "Session").PerformClick();
                Application.DoEvents();
                var menu = (MorePopoverForm)Array.Find(form.OwnedForms, f => f is MorePopoverForm);
                var dropdown = (DropdownForm)Array.Find(form.OwnedForms, f => f is DropdownForm);
                int openings = 0, hides = 0;
                form.ResolutionMenuOpening += delegate { openings++; };
                dropdown.VisibleChanged += delegate { if (!dropdown.Visible) hides++; };
                var row = menu.ResolutionRowBoundsScreen();
                var point = menu.PointToClient(new System.Drawing.Point(row.Left + row.Width / 2, row.Top + row.Height / 2));
                var coords = new IntPtr((point.Y << 16) | point.X);
                Action click = delegate {
                    Win32.SendMessage(menu.Handle, 0x0201, new IntPtr(1), coords); // WM_LBUTTONDOWN
                    Win32.SendMessage(menu.Handle, 0x0202, IntPtr.Zero, coords); // WM_LBUTTONUP
                };
                click();
                Assert(dropdown.IsOpen && openings == 1, "first click did not open the submenu");
                click();
                Assert(dropdown.IsOpen && hides == 0 && openings == 1, "click dismissed or rebuilt the open submenu");
            }
        });
        check("quick apps popover and shared floating dropdown configure and open cleanly", delegate {
            using (var form = new LauncherWindow()) {
                form.SetSession("Connected", "", true, true);
                form.SetQuickApps(new[] {
                    new AgentApp { Id = "a", Name = "Chrome", Path = @"C:\chrome.exe" },
                    new AgentApp { Id = "b", Name = "Steam", Path = @"C:\steam.exe" }
                }, "");
                Assert(form.QuickAppCount == 2, "quick apps did not populate: " + form.QuickAppCount);
            }
            using (var dd = new DropdownForm()) {
                dd.Open(new[] {
                    new DropdownEntry { Label = "1280 × 720", Meta = "720p" },
                    new DropdownEntry { Label = "1920 × 1080", Meta = "1080p", Checked = true }
                }, new System.Drawing.Rectangle(-19000, -19000, 200, 30), false, 200f, 1f);
                Assert(dd.IsOpen && dd.EntryCount == 2, "floating dropdown did not open");
                dd.HideOverlay();
                Assert(!dd.IsOpen, "floating dropdown did not close");
            }
        });
        check("corner HUD hides during Takeover and reappears when released", delegate {
            using (var form = new LauncherWindow()) {
                form.SetSession("Connected", "", true, true);
                form.ShowInTaskbar = false;
                form.StartPosition = FormStartPosition.Manual;
                form.Location = new System.Drawing.Point(80, 80);
                form.Show();
                FindButton(form, "Session").PerformClick();
                Application.DoEvents();
                Assert(form.CornerHudVisible && form.PillDockVisible, "corner HUD should be visible in windowed View-Only mode");

                form.SetInputMode(ViewerInputMode.Takeover);
                FindButton(form, "Session").PerformClick();
                Application.DoEvents();
                Assert(!form.CornerHudVisible && form.PillDockVisible, "corner HUD remained visible during Takeover");

                form.SetInputMode(ViewerInputMode.ViewOnly);
                FindButton(form, "Session").PerformClick();
                Application.DoEvents();
                Assert(form.CornerHudVisible, "corner HUD did not reappear after releasing Takeover");
                form.Close();
            }
        });
        check("corner HUD hides Close while connected/booting and HudForm RepaintLayered preserves exact screen position", delegate {
            using (var form = new LauncherWindow()) {
                form.SetSession("Not connected", "", false, true);
                Assert(form.CornerShowsClose, "disconnected corner HUD hid Close button");
                form.SetSession("Connecting...", "", false, true);
                Assert(!form.CornerShowsClose, "booting corner HUD showed Close button");
                form.SetSession("Connected", "", true, true);
                Assert(!form.CornerShowsClose, "connected corner HUD showed Close button");
            }
            using (var toast = new NoticeToastForm()) {
                toast.Configure("Position stability test", ToastKind.Confirmation);
                var posA = new System.Drawing.Rectangle(-19500, -19500, 180, 32);
                var posB = new System.Drawing.Rectangle(-19500, -19480, 180, 32);
                toast.ShowOverlay(posA, 128, 1.5f);
                toast.ShowOverlay(posB, 255, 1.5f);
                System.Drawing.Rectangle beforeRepaint = toast.OuterBounds;
                toast.RepaintLayered();
                Assert(toast.OuterBounds == beforeRepaint && toast.ContentBounds == posB, "RepaintLayered shifted layered HUD bounds");
                toast.HideOverlay();
            }
        });
        check("Wiggle kinematics lifts, scales, oscillates with damping, and escalates amplitude per hit", delegate {
            TakeoverNudge start = WiggleKinematics.Evaluate(0f, 1);
            TakeoverNudge end = WiggleKinematics.Evaluate(WiggleKinematics.DurationMs, 1);
            Assert(!start.IsActive && !end.IsActive, "wiggle should rest at endpoints");

            float peak1 = 0f, minY1 = 0f, maxScale1 = 1f;
            float peak3 = 0f, minY3 = 0f, maxScale3 = 1f;
            for (int ms = 4; ms < WiggleKinematics.DurationMs; ms += 4) {
                TakeoverNudge n1 = WiggleKinematics.Evaluate(ms, 1);
                if (Math.Abs(n1.AngleDeg) > peak1) peak1 = Math.Abs(n1.AngleDeg);
                if (n1.OffsetY < minY1) minY1 = n1.OffsetY;
                if (n1.Scale > maxScale1) maxScale1 = n1.Scale;

                TakeoverNudge n3 = WiggleKinematics.Evaluate(ms, 3);
                if (Math.Abs(n3.AngleDeg) > peak3) peak3 = Math.Abs(n3.AngleDeg);
                if (n3.OffsetY < minY3) minY3 = n3.OffsetY;
                if (n3.Scale > maxScale3) maxScale3 = n3.Scale;
            }
            Assert(peak1 > 8.2f && peak1 <= 9.05f, "hit 1 wiggle peak out of range: " + peak1);
            Assert(minY1 <= -1.4f && maxScale1 >= 1.028f, "hit 1 wiggle missing upward lift/scale pop");
            Assert(peak3 > peak1 + 5f && minY3 < minY1 && maxScale3 > maxScale1,
                "consecutive hits did not escalate wiggle amplitude/lift/scale");
            Assert(WiggleKinematics.AmplitudeForHit(100) <= 26.01f, "escalating wiggle amplitude was not capped");
        });
        check("DirectWrite HudText measures and renders valid premultiplied pixels onto HudCanvas", delegate {
            System.Drawing.SizeF sz = HudText.Measure("Takeover", HudFontStyle.Semibold, 12.5f);
            Assert(sz.Width > 30f && sz.Height > 10f, "HudText.Measure returned invalid size: " + sz);
            using (var dib = new HudCanvas(120, 40)) {
                using (var g = System.Drawing.Graphics.FromImage(dib.Bitmap)) g.Clear(System.Drawing.Color.Transparent);
                HudText.DrawBatch(dib, new[] {
                    new HudTextCall {
                        Text = "Takeover", Style = HudFontStyle.Semibold, CssPx = 12.5f,
                        Color = System.Drawing.Color.FromArgb(205, 214, 244),
                        LogicalRect = new System.Drawing.RectangleF(8, 4, 100, 30),
                        HAlign = System.Drawing.StringAlignment.Near, VAlign = System.Drawing.StringAlignment.Center
                    }
                }, 1.5f, 0f, 0f);
                int solid = 0;
                for (int y = 0; y < dib.Height; y++)
                for (int x = 0; x < dib.Width; x++) {
                    System.Drawing.Color px = dib.Bitmap.GetPixel(x, y);
                    if (px.A > 160) solid++;
                }
                Assert(solid > 20, "HudText.DrawBatch rendered too few opaque glyph pixels: " + solid);
            }
        });
        check("Gaussian HudShadow knocks out glass interior and decays smoothly without banding", delegate {
            using (var bmp = new System.Drawing.Bitmap(140, 120, System.Drawing.Imaging.PixelFormat.Format32bppPArgb)) {
                using (var g = System.Drawing.Graphics.FromImage(bmp)) {
                    g.Clear(System.Drawing.Color.Transparent);
                    g.TranslateTransform(36f, 24f);
                    HudShadow.DrawRounded(g, new System.Drawing.RectangleF(0f, 0f, 68f, 44f), 22f, 8f, 18f, 140);
                }
                // Interior center of the pill must be knocked out so translucent glass is never muddied.
                Assert(bmp.GetPixel(70, 46).A == 0, "HudShadow bled into glass interior: alpha=" + bmp.GetPixel(70, 46).A);
                // Shadow below the pill should peak near the bottom edge and fall off smoothly to 0 before the canvas edge.
                int prev = bmp.GetPixel(70, 70).A;
                Assert(prev > 40 && prev < 140, "HudShadow below pill has unexpected peak alpha: " + prev);
                for (int y = 71; y < 118; y++) {
                    int cur = bmp.GetPixel(70, y).A;
                    Assert(cur <= prev + 1 && prev - cur <= 18, "HudShadow stepped abruptly at y=" + y + ": " + prev + " -> " + cur);
                    prev = cur;
                }
                Assert(bmp.GetPixel(70, 119).A == 0, "HudShadow clipped at bottom canvas edge: alpha=" + bmp.GetPixel(70, 119).A);
            }
        });
        check("PointFromLParam decodes negative multi-monitor coordinates without x64 overflow", delegate {
            long raw = ((long)unchecked((ushort)(short)-10) << 16) | unchecked((ushort)(short)-200);
            System.Drawing.Point pt = Win32.PointFromLParam(new IntPtr(raw));
            Assert(pt.X == -200 && pt.Y == -10, "expected (-200, -10), got " + pt);
        });
        check("AgentRpcQueue preserves operation kind across queued QuickApp launch and refresh", delegate {
            var queue = new AgentRpcQueue();
            Assert(queue.TryBegin(AgentOperation.Host(new AgentRequest { Command = "STATUS" }, true)), "initial STATUS should begin");
            Assert(!queue.TryBegin(AgentOperation.QuickAppsRefresh()), "refresh during STATUS should queue");
            Assert(!queue.TryBegin(AgentOperation.QuickAppLaunch("app-1")), "launch should supersede queued quiet refresh");
            Assert(!queue.TryBegin(AgentOperation.QuickAppsRefresh()), "quiet refresh must not overwrite queued user launch");
            Assert(!queue.TryBegin(AgentOperation.Host(new AgentRequest { Command = "STATUS" }, true)), "quiet STATUS must not overwrite queued user launch");
            AgentOperation next = queue.Finish();
            Assert(next != null && next.Kind == AgentOpKind.QuickAppLaunch && next.Request.AppId == "app-1", "queued launch was lost or misrouted");
            Assert(!queue.IsBusy, "queue should be idle after Finish");
            Assert(queue.TryBegin(AgentOperation.Host(new AgentRequest { Command = "STATUS" }, true)), "second STATUS should begin");
            Assert(!queue.TryBegin(AgentOperation.QuickAppsRefresh()), "refresh should queue when slot is empty");
            AgentOperation refresh = queue.Finish();
            Assert(refresh != null && refresh.Kind == AgentOpKind.QuickAppsRefresh, "queued QuickAppsRefresh was dropped");
            queue.DeferAutoStart();
            queue.ClearPending();
            Assert(!queue.TakeAutoStart(), "ClearPending must drop deferred auto-start");
            Assert(object.ReferenceEquals(LauncherPolicy.LocalOnlySnapshot(), LauncherPolicy.LocalOnlySnapshot()), "LocalOnlySnapshot should reuse a cached instance");
        });
        check("MorePopoverForm formats ultrawide resolution accurately and DropdownForm HandleKey navigates and closes", delegate {
            var resField = typeof(MorePopoverForm).GetField("resMeta", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            Assert(resField != null, "MorePopoverForm.resMeta field missing");
            using (var pop = new MorePopoverForm()) {
                pop.Configure(2560, 1080, true, true);
                string ultra = (string)resField.GetValue(pop);
                Assert(ultra == "2560\u00D71080" && ultra != "1080p", "ultrawide resolution mislabeled: " + ultra);
                pop.Configure(1920, 1080, true, true);
                Assert((string)resField.GetValue(pop) == "1080p", "1920x1080 should label as 1080p");
                pop.Configure(3840, 2160, true, true);
                Assert((string)resField.GetValue(pop) == "4K", "3840x2160 should label as 4K");
            }
            using (var dd = new DropdownForm()) {
                int picked = 0;
                dd.Open(new[] {
                    new DropdownEntry { Label = "Disabled row", Enabled = false, OnClick = delegate { picked = 99; } },
                    new DropdownEntry { Label = "1280 \u00D7 720", Meta = "720p", OnClick = delegate { picked = 1; } },
                    new DropdownEntry { Label = "1920 \u00D7 1080", Meta = "1080p", OnClick = delegate { picked = 2; } }
                }, new System.Drawing.Rectangle(-19000, -19000, 200, 30), false, 200f, 1f);
                Assert(dd.IsOpen, "floating dropdown did not open for keyboard test");
                Assert(dd.HandleKey(Keys.Down), "Down key did not highlight first enabled entry");
                Assert(dd.HandleKey(Keys.Enter), "Enter key did not activate highlighted entry");
                Assert(picked == 1 && !dd.IsOpen, "Down + Enter did not fire callback and close: picked=" + picked);

                dd.Open(new[] {
                    new DropdownEntry { Label = "1280 \u00D7 720", Meta = "720p" }
                }, new System.Drawing.Rectangle(-19000, -19000, 200, 30), false, 200f, 1f);
                Assert(dd.IsOpen && dd.HandleKey(Keys.Left) && !dd.IsOpen, "Left key did not close floating dropdown");
            }
        });
        check("ShowGuidance preserves Signing out booting state across SetEnding and UpdateActions without 73-char truncation", delegate {
            using (var form = new LauncherWindow()) {
                form.SetSession("Connected", "", true, true);
                form.ShowGuidance("Signing out...", "Closing the Annex desktop and the apps running in it.");
                Assert(form.StageIsBooting && form.StageTitleText == "Signing out Annex desktop",
                    "ShowGuidance Signing out did not preserve booting title: booting=" + form.StageIsBooting + " title=" + form.StageTitleText);
                form.SetEnding(true);
                Assert(form.StageIsBooting && form.StageTitleText == "Signing out Annex desktop",
                    "SetEnding(true) clobbered Signing out booting state: booting=" + form.StageIsBooting + " title=" + form.StageTitleText);
                form.SetDisplayResolution(1920, 1080);
                Assert(form.StageIsBooting && form.StageTitleText == "Signing out Annex desktop",
                    "UpdateActions during SetEnding clobbered Signing out state: booting=" + form.StageIsBooting + " title=" + form.StageTitleText);

                form.SetEnding(false);
                form.SetSession("Sign-in failed", "", false, true);
                string longGuidance = "  Windows rejected this password for the child desktop. Check your local Windows password or switch away from Hello-only sign-in before retrying.  ";
                form.ShowGuidance("That password didn't work", longGuidance);
                Assert(!form.StageIsBooting, "guidance error unexpectedly left stage booting");
                Assert(form.StageTitleText == "That password didn't work", "custom guidance title overwritten: " + form.StageTitleText);
                Assert(form.StageSubtitleText == longGuidance.Trim() && form.StageSubtitleText.Length > 100,
                    "long guidance text was truncated: len=" + form.StageSubtitleText.Length + " text=" + form.StageSubtitleText);
                form.SetBusy(false);
                Assert(form.StageTitleText == "That password didn't work" && form.StageSubtitleText == longGuidance.Trim(),
                    "subsequent UpdateActions overwrote custom guidance title or subtitle");

                form.ShowGuidance("Account locked for now", new string('x', 350));
                Assert(form.StageTitleText == "Account locked for now" && form.StageSubtitleText.Length <= 280 && form.StageSubtitleText.EndsWith("...", StringComparison.Ordinal),
                    "oversized guidance text was not capped cleanly: len=" + form.StageSubtitleText.Length);
            }
        });
        check("ParkToTray stops hudTimer and RestoreFromTray resumes it", delegate {
            using (var form = new LauncherWindow()) {
                form.ShowInTaskbar = false;
                form.StartPosition = FormStartPosition.Manual;
                form.Bounds = new System.Drawing.Rectangle(120, 140, 832, 468);
                form.Show();
                Application.DoEvents();
                Assert(form.HudTimerRunning, "hudTimer was not running after Show");
                form.ParkToTray();
                Assert(form.ParkedInTray && !form.HudTimerRunning, "ParkToTray did not stop hudTimer");
                form.RestoreFromTray();
                Assert(!form.ParkedInTray && form.HudTimerRunning, "RestoreFromTray did not resume hudTimer");
                form.Close();
            }
        });
        check("AnnexDialog.BuildPairing hosts a 4-step PairingSteps control cleanly", delegate {
            string guide = LauncherPolicy.PairingInstructions("gaming-pc", new HostSnapshot(HostState.Running, "running", 48989));
            using (Form dialog = AnnexDialog.BuildPairing("Moonlight Pairing Steps", guide)) {
                PairingSteps steps = FindSteps(dialog);
                Assert(steps != null, "BuildPairing did not host a PairingSteps control");
                Assert(steps.Steps.Length == 4, "expected 4 pairing steps, got " + steps.Steps.Length);
                Assert(steps.Height >= 100 && steps.Bottom < dialog.ClientSize.Height,
                    "PairingSteps layout collapsed or clipped: steps=" + steps.Bounds + " client=" + dialog.ClientSize);
                Assert(dialog.AcceptButton != null && dialog.CancelButton != null, "BuildPairing missing accept/cancel Close button");
            }
        });
        check("ResolutionPresets parses editable config, auto-tags aspect ratios, and appends without clobbering comments", delegate {
            ResolutionPreset[] parsed = ResolutionPresets.Parse(
                "# user header\n" +
                "2560x1600\n" +
                "2560 × 1080\n" +
                "1600x1200 Retro\n" +
                "1080x1920\n" +
                "2560x1600 Duplicate\n" +
                "99x99\n" +
                "garbage line\n" +
                "3840x2160\n");
            Assert(parsed.Length == 5, "expected 5 valid unique presets, got " + parsed.Length);
            Assert(parsed[0].Width == 2560 && parsed[0].Height == 1600 && parsed[0].DisplayTag == "16:10", "16:10 tag mismatch: " + parsed[0].DisplayTag);
            Assert(parsed[1].Width == 2560 && parsed[1].Height == 1080 && parsed[1].DisplayTag == "21:9", "21:9 tag mismatch: " + parsed[1].DisplayTag);
            Assert(parsed[2].Width == 1600 && parsed[2].Height == 1200 && parsed[2].DisplayTag == "Retro", "custom tag lost: " + parsed[2].DisplayTag);
            Assert(parsed[3].Width == 1080 && parsed[3].Height == 1920 && parsed[3].DisplayTag == "9:16", "portrait tag mismatch: " + parsed[3].DisplayTag);
            Assert(parsed[4].Width == 3840 && parsed[4].Height == 2160 && parsed[4].DisplayTag == "4K", "4K tag mismatch: " + parsed[4].DisplayTag);
            Assert(ResolutionPresets.Parse("# empty only\nbad").Length == 3, "invalid presets did not fall back to defaults");

            string tmpDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "annex-res-" + Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(tmpDir);
            try {
                string cfgPath = ConfigStore.FilePath(tmpDir);
                System.IO.File.WriteAllText(cfgPath, "# keep this comment\r\n[display]\r\npresets = [\r\n  \"1920x1200\",\r\n]\r\n");
                Assert(ConfigStore.AddPreset(tmpDir, 2560, 1600), "AddPreset failed to add new entry");
                Assert(!ConfigStore.AddPreset(tmpDir, 2560, 1600), "AddPreset added duplicate entry");
                string text = System.IO.File.ReadAllText(cfgPath);
                Assert(text.Contains("# keep this comment") && text.Contains("2560x1600"), "AddPreset clobbered comments or missed entry");
            } finally {
                if (System.IO.Directory.Exists(tmpDir)) System.IO.Directory.Delete(tmpDir, true);
            }
        });
        check("LauncherWindow shapes initial and live PiP bounds to non-16:9 aspect ratios", delegate {
            using (var form = new LauncherWindow()) {
                form.SetDisplayResolution(2560, 1600);
                double r1610 = (double)form.ClientSize.Width / form.ClientSize.Height;
                Assert(Math.Abs(r1610 - 1.6) < 0.03, "initial 16:10 window ratio was still 16:9: " + form.ClientSize + " (" + r1610 + ")");

                form.SetDisplayResolution(2560, 1080);
                double r219 = (double)form.ClientSize.Width / form.ClientSize.Height;
                Assert(Math.Abs(r219 - (2560.0 / 1080.0)) < 0.05, "initial 21:9 window ratio mismatch: " + form.ClientSize + " (" + r219 + ")");

                form.SetDisplayResolution(1080, 1920);
                Assert(form.ClientSize.Height > form.ClientSize.Width, "initial portrait 9:16 window was not portrait: " + form.ClientSize);

                form.ShowInTaskbar = false;
                form.StartPosition = FormStartPosition.Manual;
                form.Location = new System.Drawing.Point(80, 80);
                form.Show();
                Application.DoEvents();
                form.SetDisplayResolution(1600, 1200);
                double r43 = (double)form.ClientSize.Width / form.ClientSize.Height;
                Assert(Math.Abs(r43 - (4.0 / 3.0)) < 0.03, "live switch to 4:3 did not reshape window: " + form.ClientSize + " (" + r43 + ")");
                form.Close();
            }
        });
        check("AnnexDialog.BuildCustomResolution validates input, splits WxH paste, and previews aspect ratio", delegate {
            Func<CustomResolutionResult> read;
            using (Form dialog = AnnexDialog.BuildCustomResolution(1920, 1080, ResolutionPresets.FormatAspectRatio, out read)) {
                TextBox wBox = dialog.Controls.Find("CustomWidthBox", true)[0] as TextBox;
                TextBox hBox = dialog.Controls.Find("CustomHeightBox", true)[0] as TextBox;
                Label preview = dialog.Controls.Find("CustomRatioPreview", true)[0] as Label;
                Control apply = dialog.Controls.Find("ApplyCustomButton", true)[0];
                Assert(wBox != null && hBox != null && preview != null && apply != null, "Custom resolution controls missing");
                Assert(apply.Enabled && preview.Text.Contains("16:9"), "initial custom resolution preview invalid: " + preview.Text);

                wBox.Text = "2560x1600";
                Assert(wBox.Text == "2560" && hBox.Text == "1600", "WxH paste did not split: " + wBox.Text + " / " + hBox.Text);
                Assert(apply.Enabled && preview.Text.Contains("16:10"), "16:10 preview missing after paste: " + preview.Text);
                CustomResolutionResult res = read();
                Assert(res != null && res.Width == 2560 && res.Height == 1600 && res.SaveToPresets, "readResult did not return 2560x1600");

                wBox.Text = "50";
                Assert(!apply.Enabled && read() == null, "out-of-range width left Apply enabled");
            }
        });
    }
    public sealed class InputSettings { public int KeyboardHookMode { get; set; } }
    public sealed class InputClient {
        public InputSettings SecuredSettings2 { get; private set; } public int Connections { get; private set; }
        public InputClient() { SecuredSettings2 = new InputSettings(); }
        public void Connect() { if (SecuredSettings2.KeyboardHookMode != 1) throw new Exception("Connect before keyboard routing"); Connections++; SecuredSettings2.KeyboardHookMode = 0; }
    }
    public sealed class UnsupportedInputClient { public void Connect() { } }
}
