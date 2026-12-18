using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Reflection;
using System.Linq;
using System.Windows.Forms;
using Annex.Platform;
using Annex.Core;
using Annex.Hud;
using Annex.App;

public static class LauncherTests
{
    static Button FindButton(Control parent, string name) => Test.Find<Button>(parent, b => b.AccessibleName == name);
    static TextBox FindField(Control parent, string name) => Test.Find<TextBox>(parent, f => f.AccessibleName == name);
    static PairingSteps FindSteps(Control parent) => Test.Find<PairingSteps>(parent);
    static Label ErrorLabel(Form form) => Test.Find<Label>(form, l => !(l is LinkLabel) && l.ForeColor == Theme.Bad);

    static LauncherWindow CreateWithSunshine(HostState state = HostState.Waiting, bool connected = false, int port = 48989)
    {
        string sunId = new string('a', 64);
        var form = new LauncherWindow();
        if (connected) form.SetSession("Connected", true, true);
        form.SetDiscovery(new AgentReply {
            SelectionId = sunId,
            Hosts = new[] { new AgentHost { Id = sunId, Name = "Sunshine", Path = @"C:\Annex\Hosts\Sunshine\sunshine.exe", Version = "2026.1" } },
            Status = new HostSnapshot(state, state.ToString(), state == HostState.Unavailable || state == HostState.Checking ? 0 : port)
        });
        return form;
    }

    public static void Run(Action<string, Action> check)
    {
        check("Tailscale status uses self, honors MagicDNS and ignores disconnected nodes", delegate {
            const string json = """{"BackendState":"Running","Self":{"Online":true,"DNSName":"renamed.tail.ts.net.","TailscaleIPs":["fd7a::1","100.67.89.1"]},"CurrentTailnet":{"MagicDNSEnabled":true},"Peer":{"other":{"DNSName":"wrong."}}}""";
            var choices = ClientAddress.ParseStatus(json).ToArray();
            Test.Assert(choices.Length == 2 && choices[0].Host == "100.67.89.1" && choices[1].Host == "renamed.tail.ts.net", "wrong local node");
            Test.Assert(ClientAddress.ParseStatus(json.Replace("Enabled\":true", "Enabled\":false")).Single().Host == choices[0].Host, "disabled DNS offered");
            Test.Assert(!ClientAddress.ParseStatus(json.Replace("Running", "Stopped")).Any() && !ClientAddress.ParseStatus("{}").Any(), "missing or stopped node offered");
        });
        check("Custom targets follow host port changes in both copy and pairing instructions", delegate {
            Test.Assert(!ClientAddress.ValidHost("pc:9999") && !ClientAddress.ValidHost("https://pc") && ClientAddress.ValidHost("fd7a::1"), "invalid host validation");
            using var form = CreateWithSunshine(HostState.Running, true);
            form.SetAddressConfig(Config.Parse("[streaming]\naddress = 'custom'\ncustom_host = 'fd7a::1'"));
            Test.Assert(FindField(form, "Client pairing address").Text == "[fd7a::1]:48989", "wrong copy target");
            form.SetHost(new HostSnapshot(HostState.Running, "running", 49989));
            Test.Assert(FindSteps(form).Text.Contains("[fd7a::1]:49989") && FindField(form, "Client pairing address").Text == "[fd7a::1]:49989", "stale port");
        });
        check("LauncherPolicy handles session transitions, discovery snapshots, host actions, settings URL, and pairing guide", delegate {
            foreach (HostState state in new[] { HostState.Missing, HostState.Unknown, HostState.Waiting }) {
                var discovery = new HostSnapshot(state, "local", 0);
                Test.Assert(ReferenceEquals(discovery, LauncherPolicy.ForSession(discovery, 0, 0)), "poll erased local discovery");
            }
            var prev = new HostSnapshot(HostState.Running, "running", 48989);
            var checking = LauncherPolicy.ForSession(prev, 7, 8);
            Test.Assert(checking.State == HostState.Checking && checking.BasePort == 0 && ReferenceEquals(prev, LauncherPolicy.ForSession(prev, 7, 7)) && LauncherPolicy.ForSession(prev, 7, 0).State == HostState.Waiting, "session host transition wrong");

            var failed = new HostDiscoveryResult { Installations = Array.Empty<HostInstallation>(), Diagnostics = new[] { "denied" } };
            Test.Assert(LauncherPolicy.DiscoverySnapshot(failed, false).State == HostState.Unknown, "failed scan appeared absent");
            failed.Diagnostics = Array.Empty<string>();
            Test.Assert(LauncherPolicy.DiscoverySnapshot(failed, false).State == HostState.Missing, "clean empty scan missed");

            foreach (HostState state in new[] { HostState.Waiting, HostState.Checking, HostState.Unknown, HostState.Unavailable, HostState.Missing, HostState.Starting, HostState.Running }) {
                Test.Assert(!LauncherPolicy.CanStartHost(new HostSnapshot(state, "", 48989), true) && !new HostAutoStartPolicy().ShouldStart(7, state, true), "unsafe start for " + state);
            }
            Test.Assert(LauncherPolicy.CanStartHost(new HostSnapshot(HostState.Stopped, "", 48989), true) && LauncherPolicy.CanStartHost(new HostSnapshot(HostState.Error, "", 48989), true), "valid start blocked");
            Test.Assert(!LauncherPolicy.CanStartHost(new HostSnapshot(HostState.Stopped, "", 48989), false) && !LauncherPolicy.CanStartHost(new HostSnapshot(HostState.Error, "", 0), true), "disconnected/invalid start allowed");
            Test.Assert(LauncherPolicy.SettingsUrl(new HostSnapshot(HostState.Running, "", 48989)) == "https://127.0.0.1:48990/" && LauncherPolicy.SettingsUrl(new HostSnapshot(HostState.Stopped, "", 48989)) == null && LauncherPolicy.SettingsUrl(new HostSnapshot(HostState.Running, "", 65535)) == null, "settings URL validation failed");

            string guide = LauncherPolicy.PairingInstructions("gaming-pc", new HostSnapshot(HostState.Running, "running", 50000));
            Test.Assert(guide.Contains("normal desktop") && guide.Contains("https://127.0.0.1:50001/") && guide.Contains("gaming-pc:50000") && guide.Contains("PIN") && guide.Contains("Moonlight"), "pairing guide incomplete");
            string badGuide = LauncherPolicy.PairingInstructions("gaming-pc", new HostSnapshot(HostState.Missing, "missing", 0));
            Test.Assert(!badGuide.Contains("https://") && !badGuide.Contains("gaming-pc:0") && badGuide.Contains("Start") && badGuide.Contains("Sunshine"), "invalid pairing guide wrong");
        });
        check("HostAutoStartPolicy auto-starts once per session/selection, respects Suppress, running, and none", delegate {
            var policy = new HostAutoStartPolicy();
            Test.Assert(!policy.ShouldStart(7, HostState.Stopped, false) && policy.ShouldStart(7, HostState.Stopped, true), "wait-for-connect failed");
            for (int i = 0; i < 5; i++) Test.Assert(!policy.ShouldStart(7, HostState.Stopped, true), "repeated auto-start");
            Test.Assert(policy.ShouldStart(8, HostState.Stopped, true), "new child did not auto-start");

            var sel = new HostAutoStartPolicy();
            Test.Assert(sel.ShouldStart(7, "first", HostState.Stopped, true) && !sel.ShouldStart(7, "first", HostState.Stopped, true) && sel.ShouldStart(7, "second", HostState.Stopped, true) && !sel.ShouldStart(7, HostSelection.NoneId, HostState.Stopped, true), "selection auto-start wrong");
            var run = new HostAutoStartPolicy();
            Test.Assert(!run.ShouldStart(7, "apollo", HostState.Running, true) && !run.ShouldStart(7, "apollo", HostState.Stopped, true) && run.ShouldStart(7, "sunshine", HostState.Stopped, true), "stop after running re-triggered");
            var sup = new HostAutoStartPolicy(); sup.Suppress(7, "apollo");
            Test.Assert(!sup.ShouldStart(7, "apollo", HostState.Stopped, true) && sup.ShouldStart(8, "apollo", HostState.Stopped, true), "Suppress scope wrong");
        });
        check("SessionRequestGate, SessionConfirmation, and ChildSessionController reject stale or replacement children", delegate {
            var gate = new SessionRequestGate(); gate.Update(7, true); int t1 = gate.Generation;
            Test.Assert(gate.Accepts(t1, 7), "current rejected");
            gate.Select("first"); var c1 = new SessionConfirmation(gate, 7); int t2 = gate.Generation;
            gate.Select("second"); Test.Assert(!gate.Accepts(t2, 7) && !c1.CanProceed(7), "selection kept old approval");
            gate.Update(7, false); gate.Update(7, true); Test.Assert(!gate.Accepts(t1, 7), "reused child accepted stale token");
            var c2 = new SessionConfirmation(gate, 7); gate.Update(8, true); Test.Assert(!c2.CanProceed(8), "confirmation followed replacement");
            var c3 = new SessionConfirmation(gate, 8); gate.Close(); Test.Assert(!c3.CanProceed(8) && !gate.Accepts(gate.Generation, 8), "closed gate accepted work");

            uint actual = 8, target = 0;
            var controller = new ChildSessionController(() => actual, id => target = id);
            Test.Assert(Test.Refused<InvalidOperationException>(() => controller.ShutdownConfirmed(7, 1, 1)) && target == 0, "replacement child signed out");
            actual = 7; controller.ShutdownConfirmed(7, 1, 1); Test.Assert(target == 7, "approved child not signed out");
        });
        check("RDP input routing is set before every connection and failures are reported", delegate {
            var fake = new InputClient(); string diagnostic = null;
            RdpInputSettings.Connect(fake, text => diagnostic = text); RdpInputSettings.Connect(fake, text => diagnostic = text);
            Test.Assert(fake.Connections == 2 && fake.SecuredSettings2.KeyboardHookMode == 0 && diagnostic == null, "remote routing not applied: " + diagnostic);
            RdpInputSettings.Connect(new UnsupportedInputClient(), text => diagnostic = text);
            Test.Assert(diagnostic != null && diagnostic.Length <= 512, "unsupported input property hidden");
        });
        check("SignInFailure, SignInAccount, and PasswordForm handle refusals, empty-password confirmation, and Hello-only links", delegate {
            foreach (int reason in new[] { 2055, 2567, 2823, 3079, 3335, 3591, 3847, 4615 }) Test.Assert(SignInFailure.IsSignInFailure(reason), "refusal missed: " + reason);
            foreach (int reason in new[] { 0, 1, 2, 3, 264, 516, 772, 1032, 2308, 3848, 4871 }) Test.Assert(!SignInFailure.IsSignInFailure(reason), "disconnect treated as refusal: " + reason);
            Test.Assert(SignInFailure.ForgetPassword(SignInFailure.WrongPassword) && !SignInFailure.ForgetPassword(SignInFailure.AccountLockedOut) && SignInFailure.PasswordExpired == 0xF07 && SignInFailure.ForgetPassword(3847), "ForgetPassword policy wrong");

            var local = new SignInAccount(false, null, false);
            var ms = new SignInAccount(true, "player@example.com", false);
            var hello = new SignInAccount(true, "player@example.com", true);
            Test.Assert(local.PasswordHint(@"PC\player").Contains(@"PC\player") && local.PasswordHint(@"PC\player").Contains("PIN"), "local hint wrong");
            Test.Assert(ms.PasswordHint(@"PC\player").Contains("Microsoft account password") && ms.PasswordHint(@"PC\player").Contains("player@example.com"), "MS hint wrong");
            Test.Assert(hello.FailureHelp(@"PC\player", SignInFailure.WrongPassword).Contains("only allow Windows Hello sign-in")
                && local.FailureHelp(@"PC\player", SignInFailure.AccountLockedOut).Contains("locked")
                && local.FailureHelp(@"PC\player", SignInFailure.AccountRestricted).Contains("without a password"), "failure help missing details");

            using (var form = Program.PasswordForm(@"PC\player", out TextBox box, _ => throw new Exception("empty must not be pre-checked"))) {
                form.ShowInTaskbar = false; form.StartPosition = FormStartPosition.Manual; form.Location = new Point(-20000, -20000);
                form.Show(); Application.DoEvents();
                var save = Test.Find<Button>(form, b => b.Text == "Save");
                save.PerformClick(); Application.DoEvents();
                Test.Assert(form.DialogResult == DialogResult.None && ErrorLabel(form).Text.Contains("Save again"), "first empty Save closed dialog");
                save.PerformClick(); Application.DoEvents();
                Test.Assert(form.DialogResult == DialogResult.OK, "confirmed empty password refused");
                form.Close();
            }
            int checks = 0;
            using (var form = Program.PasswordForm(@"PC\player", out TextBox box, _ => { checks++; return true; })) {
                form.ShowInTaskbar = false; form.StartPosition = FormStartPosition.Manual; form.Location = new Point(-20000, -20000);
                form.Show(); Application.DoEvents();
                var save = Test.Find<Button>(form, b => b.Text == "Save");
                save.PerformClick(); box.Text = "x"; box.Text = ""; save.PerformClick(); Application.DoEvents();
                Test.Assert(form.DialogResult == DialogResult.None, "stale empty confirmation accepted");
                box.Text = "typo"; save.PerformClick(); Application.DoEvents();
                Test.Assert(checks == 1 && form.DialogResult == DialogResult.None && ErrorLabel(form).Text.Contains("rejected"), "wrong password not caught");
                form.Close();
            }
            using (var form = Program.PasswordForm(@"PC\player", out TextBox box, null, hello)) {
                var link = Test.Find<LinkLabel>(form);
                var save = Test.Find<Button>(form, b => b.Text == "Save");
                Test.Assert(link != null && link.Text.Contains("Sign-in options") && link.LinkArea.Length > 0 && box.AccessibleName == "Microsoft account password" && save.Top > link.Bottom, "Hello-only dialog layout wrong");
            }
        });
        check("LauncherWindow host posture, disconnect revocation, none mode, and accessible names", delegate {
            using (var form = new LauncherWindow()) {
                form.SetSession("Ready", false, true);
                form.SetDiscovery(new AgentReply { Status = new HostSnapshot(HostState.Missing, "No streaming host detected.", 0), Diagnostic = "denied" });
                Test.Assert(FindButton(form, "Start desktop").Enabled && Test.HasText(form, "No host detected") && !FindButton(form, "Start host").Enabled, "host absence state wrong");
                form.SetDiscovery(new AgentReply { Status = new HostSnapshot(HostState.Unavailable, "Upgrade helper", 0) });
                Test.Assert(Test.HasText(form, "Helper unavailable") && !Test.HasText(form, "No host detected"), "unavailable mislabeled");

                form.SetSession("Connected", true, true);
                Test.Assert(FindButton(form, "Show desktop") != null, "connected action name not updated");
                string id = new string('a', 64);
                form.SetDiscovery(new AgentReply { SelectionId = id, Hosts = new[] { new AgentHost { Id = id, Name = "Apollo", Path = @"C:\long folder 日本語\sunshine.exe", Version = "0.4" } }, Status = new HostSnapshot(HostState.Stopped, "off", 48989) });
                Test.Assert(FindButton(form, "Start Apollo").Enabled && Test.HasText(form, "Apollo is off") && FindButton(form, "Open app").Enabled, "Apollo selection not represented");
                form.SetDiscovery(new AgentReply { SelectionId = HostSelection.NoneId, Hosts = new[] { new AgentHost { Id = id, Name = "Apollo", Path = @"C:\Apollo\sunshine.exe", Version = "0.4" } }, Status = LauncherPolicy.LocalOnlySnapshot() });
                Test.Assert(form.LocalOnlyHost && Test.HasText(form, "Local desktop only") && !FindButton(form, "Start host").Visible && !FindButton(form, "Copy address").Enabled && FindButton(form, "Open app").Enabled && FindButton(form, "Takeover").Enabled, "none host posture wrong");
            }
            using (var form = CreateWithSunshine(HostState.Checking)) Test.Assert(Test.HasText(form, "Checking Sunshine"), "checking mislabeled");
            using (var form = CreateWithSunshine(HostState.Running, connected: true, port: 50000)) {
                var field = FindField(form, "Sunshine web UI URL");
                Test.Assert(field != null && field.ReadOnly && field.Text == "https://127.0.0.1:50001/" && FindButton(form, "Copy settings URL").Enabled && FindButton(form, "Open Sunshine settings").Enabled, "running Sunshine actions missing");
                form.SetSession("Disconnected", false, true);
                Test.Assert(!FindButton(form, "Open Sunshine settings").Enabled && !FindButton(form, "Copy settings URL").Enabled, "disconnected window kept host actions");
                form.SetHost(new HostSnapshot(HostState.Stopped, "off", 48989));
                Test.Assert(!FindButton(form, "Start Sunshine").Enabled, "disconnected window offered Start Sunshine");
            }
            using (var form = CreateWithSunshine(HostState.Unavailable))
                Test.Assert(!FindButton(form, "Copy address").Enabled && !FindButton(form, "Copy settings URL").Enabled, "unavailable host kept copy actions");
        });
        check("expanded pairing steps, minimum PiP size, and DPI scaling stay readable without crowding stage", delegate {
            using (var form = CreateWithSunshine(HostState.Running, connected: true)) {
                var steps = FindSteps(form);
                Test.Assert(steps.Text.Contains("\r\n\r\n2.") && steps.Text.Contains("\r\n\r\n4.") && steps.AccessibleDescription == steps.Text && steps.Steps.Length == 4 && !steps.Steps[1].StartsWith("2.", StringComparison.Ordinal), "pairing steps formatting wrong");
                float s = Theme.Scale(form);
                Test.Assert(form.MinimumSize.Width >= (int)Math.Round(384 * s) && form.MinimumSize.Height >= (int)Math.Round(216 * s) && form.ClientSize.Width >= form.MinimumSize.Width, "DPI minimum size wrong");
                form.ShowInTaskbar = false; form.StartPosition = FormStartPosition.Manual; form.Location = new Point(-20000, -20000);
                form.Show(); Application.DoEvents();
                FindButton(form, "Streaming host").PerformClick();
                Test.Assert(!FindButton(form, "Copy address").Enabled && FindField(form, "Client pairing address").Text == "", "temporary computer name was copyable");
                Application.DoEvents();
                FindButton(form, "Show pairing steps").PerformClick(); Application.DoEvents();
                Test.Assert(steps.Visible && steps.Height >= 100 && steps.Height <= 320, "steps height wrong: " + steps.Height);
                var workspace = form.Controls.Find("DesktopWorkspace", true)[0];
                Test.Assert(workspace.ClientSize == form.ClientSize, "popover crowded desktop stage");
                form.Size = form.MinimumSize; Application.DoEvents();
                Test.Assert(workspace.ClientSize == form.ClientSize && FindButton(form, "Copy settings URL").Enabled, "minimum PiP lost stage or actions");
                form.Close();
            }
        });
        check("RdpBox EnsureOcx creates non-null ActiveX instance and fills workspace on reveal without bright flash", delegate {
            using (var form = new LauncherWindow()) using (var rdp = new RdpBox()) {
                form.ShowInTaskbar = false; form.StartPosition = FormStartPosition.Manual; form.Location = new Point(-20000, -20000);
                form.Show(); Application.DoEvents();
                form.AttachViewer(rdp);
                Test.Assert(rdp.EnsureOcx() != null && rdp.Ocx != null, "EnsureOcx left Ocx null");
                var workspace = form.Controls.Find("DesktopWorkspace", true)[0];
                Test.Assert(rdp.Size == workspace.ClientSize, "EnsureOcx collapsed RdpBox");
                form.RevealViewer(); Application.DoEvents();
                Test.Assert(rdp.Visible && rdp.Size == workspace.ClientSize, "RevealViewer size mismatch");
                using (var snap = new Bitmap(Math.Max(1, rdp.Width), Math.Max(1, rdp.Height))) {
                    using (var g = Graphics.FromImage(snap)) {
                        IntPtr hdc = g.GetHdc();
                        try { Win32.PrintWindow(rdp.Handle, hdc, 2); } finally { g.ReleaseHdc(hdc); }
                    }
                    Color mid = snap.GetPixel(snap.Width / 2, snap.Height / 2);
                    Test.Assert(mid.R < 40 && mid.G < 40 && mid.B < 40, "RdpBox flashed bright color: " + mid);
                }
                Test.Assert(!rdp.NativeInputEnabled, "RdpBox input enabled in View-Only");
                form.SetSession("Connected", true, true);
                form.SetInputMode(ViewerInputMode.Takeover); Test.Assert(rdp.NativeInputEnabled, "Takeover did not enable RdpBox");
                form.SetInputMode(ViewerInputMode.ViewOnly); Test.Assert(!rdp.NativeInputEnabled, "Release did not disable RdpBox");
                form.DetachViewer(rdp); form.Close();
            }
        });
        check("Resume stays active until the desktop is visible", delegate {
            using (var form = new LauncherWindow()) using (var viewer = new Panel()) {
                form.AttachViewer(viewer);
                var stage = Test.Find<StagePanel>(form);
                form.SetSession("Ready", false, true);
                Test.Assert(stage.Action == StageAction.Start, "expected Start");
                form.SetDetachedSession(true);
                Test.Assert(stage.Action == StageAction.Resume, "expected Resume");
                form.SetSession("Connecting...", false, true);
                Test.Assert(stage.Action == StageAction.Resuming, "expected Resuming");
                form.SetSession("Connected", true, true);
                form.SetDetachedSession(false);
                Test.Assert(stage.Action == StageAction.Resuming, "lost Resume before first frame");
                form.RevealViewer();
                Test.Assert(stage.Action == StageAction.None, "action remained after reveal");
            }
        });
        check("detached session enables Shutdown and ParkToTray preserves workspace while pausing hudTimer", delegate {
            using (var form = new LauncherWindow()) using (var dummy = new Panel()) {
                form.SetSession("Not connected", false, true);
                Button shutdown = FindButton(form, "Shutdown");
                Test.Assert(shutdown != null && !shutdown.Enabled, "Shutdown enabled with no session");
                form.SetDetachedSession(true); Test.Assert(shutdown.Enabled && FindButton(form, "Resume desktop").Enabled, "detached session must allow Resume and Shutdown");
                form.SetDetachedSession(false); Test.Assert(!shutdown.Enabled && FindButton(form, "Start desktop").Enabled, "idle desktop must allow only Start");

                form.ShowInTaskbar = false; form.StartPosition = FormStartPosition.Manual; form.Bounds = new Rectangle(120, 140, 960, 680);
                form.AttachViewer(dummy); form.RevealViewer(); form.Show(); Application.DoEvents();
                Size beforeSize = dummy.ClientSize;
                Test.Assert(form.HudTimerRunning, "hudTimer not running after Show");
                form.ParkToTray();
                Test.Assert(form.ParkedInTray && !form.HudTimerRunning && form.WindowState == FormWindowState.Normal && form.Visible && dummy.Visible && dummy.ClientSize == beforeSize && beforeSize.Width > 200 && form.Left <= -15000, "ParkToTray state wrong");
                form.RestoreFromTray();
                Test.Assert(!form.ParkedInTray && form.HudTimerRunning && form.Left == 120 && form.Top == 140, "RestoreFromTray state wrong");
                form.Close();
            }
        });
        check("Ambient light samples the two outer edges without mixing in the center", delegate {
            using var frame = new HudCanvas(400, 320);
            foreach (bool sides in new[] { true, false }) {
                using (var g = Graphics.FromImage(frame.Bitmap)) {
                    g.Clear(Color.Green);
                    var edge = new Rectangle(0, 0, sides ? frame.Width / 8 : frame.Width, sides ? frame.Height : frame.Height / 8);
                    g.FillRectangle(Brushes.Red, edge);
                    edge.Offset(frame.Width - edge.Width, frame.Height - edge.Height);
                    g.FillRectangle(Brushes.Blue, edge);
                }
                var colors = AmbientLight.ReadEdges(frame.Hdc, frame.Size, sides);
                Test.Assert(colors != null && colors.Length > 0 && colors.Take(colors.Length / 2).All(c => c.R > 240 && c.B < 10)
                    && colors.Skip(colors.Length / 2).All(c => c.B > 240 && c.R < 10), "ambient edges reversed or mixed");
            }
        });
        check("Fullscreen soft scenes retain the correct margins and blend across each boundary", delegate {
            using var frame = new Bitmap(320, 180);
            using var scene = new Bitmap(320, 180);
            using (var g = Graphics.FromImage(frame)) g.Clear(Color.White);
            var screen = new Size(3840, 2160);
            void Compose(double ratio) => ResolutionTransition.ComposeSoftScene(scene, frame, screen, LauncherWindow.FitViewport(screen, ratio), null);
            Compose(21.0 / 9);
            Test.Assert(scene.GetPixel(160, 2).R < 40 && scene.GetPixel(2, 90).R > 230 && scene.GetPixel(160, 21).R is > 60 and < 210, "lost the soft top margin");
            Compose(16.0 / 10);
            Test.Assert(scene.GetPixel(2, 90).R < 40 && scene.GetPixel(160, 2).R > 230 && scene.GetPixel(16, 90).R is > 60 and < 210, "lost the soft left margin");
        });
        check("Fullscreen fits either axis and centers odd gutters", delegate {
            Test.Assert(LauncherWindow.FitViewport(new Size(3840, 2160), 1.6) == new Rectangle(192, 0, 3456, 2160), "16:10 stretched");
            Test.Assert(LauncherWindow.FitViewport(new Size(1920, 1201), 16.0 / 9) == new Rectangle(0, 60, 1920, 1080), "letterbox misplaced");
            Test.Assert(LauncherWindow.FitViewport(new Size(1920, 1080), 0.5) == new Rectangle(690, 0, 540, 1080), "portrait cropped");
        });
        check("Takeover shield and Fullscreen toggle preserve HWNDs, bounds, and ViewOnly safety", delegate {
            using (var form = new LauncherWindow()) using (var viewer = new Panel()) {
                form.ShowInTaskbar = false; form.StartPosition = FormStartPosition.Manual;
                var initial = new Rectangle(140, 160, 960, 540); form.Bounds = initial;
                form.AttachViewer(viewer); form.Show(); Application.DoEvents();
                IntPtr formHwnd = form.Handle, viewerHwnd = viewer.Handle;
                Test.Assert(form.InputMode == ViewerInputMode.ViewOnly && !viewer.Enabled, "viewer accepted input before connect");
                form.SetInputMode(ViewerInputMode.Takeover); Test.Assert(form.InputMode == ViewerInputMode.ViewOnly, "Takeover armed disconnected");
                form.SetSession("Connected", true, true); form.RevealViewer();
                FindButton(form, "Takeover").PerformClick(); Test.Assert(form.InputMode == ViewerInputMode.Takeover && viewer.Enabled && FindButton(form, "Release") != null, "Takeover click failed");
                FindButton(form, "Release").PerformClick(); Test.Assert(form.InputMode == ViewerInputMode.ViewOnly && !viewer.Enabled, "Release click failed");
                form.SetInputMode(ViewerInputMode.Takeover);
                form.SetSession("Reconnecting...", false, true); Test.Assert(form.InputMode == ViewerInputMode.ViewOnly && !viewer.Enabled, "disconnect left Takeover armed");
                form.SetSession("Connected", true, true); form.SetInputMode(ViewerInputMode.Takeover);

                form.ToggleFullscreen();
                Test.Assert(form.IsFullscreen && form.Handle == formHwnd && viewer.Handle == viewerHwnd && viewer.Bounds == LauncherWindow.FitViewport(form.ClientSize, 16.0 / 9) && form.InputMode == ViewerInputMode.Takeover && viewer.Enabled, "entering fullscreen broke HWND or Takeover");
                form.SetDisplayResolution(1024, 1024);
                Application.DoEvents();
                Test.Assert(viewer.Bounds == LauncherWindow.FitViewport(form.ClientSize, 1) && viewer.Handle == viewerHwnd, "fullscreen aspect change lost the viewer");
                form.SetDisplayResolution(1280, 720);
                form.ToggleFullscreen();
                Test.Assert(!form.IsFullscreen && form.Handle == formHwnd && viewer.Handle == viewerHwnd && form.Bounds == initial && form.InputMode == ViewerInputMode.Takeover && viewer.Enabled, "exiting fullscreen broke HWND or bounds");
                form.ParkToTray(); Test.Assert(form.InputMode == ViewerInputMode.Takeover && !viewer.Enabled, "ParkToTray did not suspend input");
                form.RestoreFromTray(); Test.Assert(form.InputMode == ViewerInputMode.Takeover && viewer.Enabled, "RestoreFromTray did not resume input");
                form.Close();
            }
        });
        check("Startup ignores pointer input and accepts Escape at minimum size", delegate {
            using (var form = new LauncherWindow()) {
                int starts = 0, cancel = 0;
                form.StartDesktopRequested += delegate { starts++; };
                form.CancelStartRequested += delegate { cancel++; };
                form.ShowInTaskbar = false;
                form.Size = form.MinimumSize;
                form.SetSession("Ready", false, true);
                form.Show(); Application.DoEvents();
                var stage = Test.Find<StagePanel>(form);
                stage.Refresh();
                var button = stage.ActionBounds;
                var coords = new IntPtr(((button.Top + button.Height / 2) << 16) | (button.Left + button.Width / 2));
                void ClickButton()
                {
                    Win32.SendMessage(stage.Handle, 0x0201, new IntPtr(1), coords);
                    Win32.SendMessage(stage.Handle, 0x0202, IntPtr.Zero, coords);
                }
                Win32.SendMessage(stage.Handle, 0x0200, IntPtr.Zero, coords);
                ClickButton();
                Test.Assert(starts == 1 && cancel == 0, "Start did not fire");
                foreach (bool resume in new[] { false, true }) {
                    int before = cancel;
                    form.SetDetachedSession(resume);
                    form.SetSession("Connecting...", false, true);
                    stage.Refresh();
                    Test.Assert(stage.ActionBounds == button, "action moved while connecting");
                    ClickButton();
                    Win32.SendMessage(stage.Handle, 0x0200, IntPtr.Zero, coords);
                    stage.TickMotion();
                    ClickButton();
                    Test.Assert(stage.Cursor == Cursors.Default && starts == 1 && cancel == before, "progress accepted pointer input");
                    var escape = Message.Create(form.Handle, 0x0100, (IntPtr)Keys.Escape, IntPtr.Zero);
                    Test.Assert(form.PreProcessMessage(ref escape) && cancel == before + 1, "Escape did not cancel");
                    form.SetSession("Ready", false, true);
                }
                form.ShowGuidance("Could not resume this desktop", "Try Resume again.");
                stage.Refresh();
                var retry = stage.ActionBounds;
                form.SetSession("Connecting...", false, true);
                stage.Refresh();
                Test.Assert(stage.ActionBounds == retry, "retry target moved during startup");
            }
        });
        check("Live resolution masks blank frames, handles aspect changes and releases overlays", delegate {
            if (!HudMotion.Enabled) return;
            using (var form = new LauncherWindow()) using (var viewer = new Panel()) {
                form.ShowInTaskbar = false;
                form.Size = form.MinimumSize;
                form.AttachViewer(viewer);
                form.Show(); Application.DoEvents();
                form.SetSession("Connected", true, true);
                form.RevealViewer();
                int before = form.OwnedForms.Length, probes = 0;
                Bitmap Frame()
                {
                    var frame = new Bitmap(320, 180);
                    using (var g = Graphics.FromImage(frame)) {
                        g.Clear(Color.SteelBlue);
                        g.FillRectangle(Brushes.White, 0, 0, 160, 180);
                    }
                    return frame;
                }
                Bitmap Sample() => ++probes == 2 ? null : Frame();
                var target = DisplaySettings.Parse("1600x1200x125");
                form.ChangeLiveResolution(target, Sample);
                Test.Assert(form.Revealing && viewer.Visible && form.OwnedForms.Length == before + 2, "resize cover missing");
                form.RemoteDesktopResized(1600, 1200);
                var watch = System.Diagnostics.Stopwatch.StartNew();
                while (form.Revealing && watch.ElapsedMilliseconds < 3000) {
                    Application.DoEvents();
                    System.Threading.Thread.Sleep(5);
                }
                Test.Assert(probes == 3 && !form.Revealing && form.OwnedForms.Length == before, "blank frame exposed or layers leaked");
                form.ChangeLiveResolution(DisplaySettings.Parse("1600x1200x150"), Sample);
                Test.Assert(form.Revealing, "no transition for scale only");
                form.SetSession("Disconnected", false, true);
                Test.Assert(!form.Revealing && form.OwnedForms.Length == before, "resize cover survived disconnect");
            }
        });
        check("Focus waits for a desktop sample, releases its layers, and aborts on disconnect", delegate {
            if (!HudMotion.Enabled) return;
            using (var form = new LauncherWindow()) using (var viewer = new Panel()) {
                form.ShowInTaskbar = false; form.StartPosition = FormStartPosition.Manual; form.Location = new Point(80, 80);
                form.Size = form.MinimumSize;
                form.AttachViewer(viewer);
                form.SetSession("Connecting...", false, true);
                form.Show(); Application.DoEvents();
                int before = form.OwnedForms.Length, probes = 0;
                void StartReveal()
                {
                    form.SetSession("Connected", true, true);
                    form.RevealViewer(() => {
                        if (++probes == 1) return null;
                        var frame = new Bitmap(320, 180);
                        using (var g = Graphics.FromImage(frame)) {
                            g.Clear(Color.SteelBlue);
                            g.FillRectangle(Brushes.White, 0, 0, 160, 180);
                        }
                        return frame;
                    });
                    Test.Assert(form.Revealing && !form.PillDockVisible && viewer.Visible && !viewer.Enabled, "viewer or focus layer missing");
                }
                StartReveal();
                var watch = System.Diagnostics.Stopwatch.StartNew();
                while (form.Revealing && watch.ElapsedMilliseconds < 3000) {
                    Application.DoEvents();
                    System.Threading.Thread.Sleep(5);
                }
                Test.Assert(!form.Revealing && probes == 2 && form.OwnedForms.Length == before, "first-frame retry or focus cleanup failed");
                form.ShowGuidance("Reconnecting...", "");
                StartReveal();
                form.ShowGuidance("Reconnecting...", "");
                Test.Assert(!form.Revealing && !viewer.Visible && form.OwnedForms.Length == before, "stale overlay on disconnect");
            }
        });
        check("Entry tools stay left and window controls retain their position through startup", delegate {
            using (var form = new LauncherWindow()) {
                form.ShowInTaskbar = false; form.StartPosition = FormStartPosition.Manual; form.Location = new Point(80, 80);
                form.SetSession("Ready", false, true);
                form.Show(); form.Size = form.MinimumSize; Application.DoEvents(); FindButton(form, "Session").PerformClick();
                float s = Theme.Scale(form);
                Rectangle corner = form.CornerHudBounds;
                Test.Assert(form.PillDockBounds.Left == form.Left + Theme.Px(10, s) && form.PillDockBounds.Width < Theme.Px(70, s), "entry tools still centered");
                var menu = (MorePopoverForm)Array.Find(form.OwnedForms, f => f is MorePopoverForm);
                Test.Assert(menu.HandleKey(Keys.Down) && menu.HandleKey(Keys.Enter) && form.IsFullscreen, "session menu did not enter fullscreen");
                form.SetFullscreen(false);
                form.SetSession("Connecting...", false, true);
                Test.Assert(!form.PillDockVisible && !FindButton(form, "Start desktop").Enabled, "startup exposed a second Start action");
                form.SetSession("Connected", true, true);
                FindButton(form, "Session").PerformClick();
                Test.Assert(form.CornerHudBounds == corner && form.PillDockBounds.Right < corner.Left, "corner controls shifted or collided");
            }
        });
        check("unified top pill dock, corner HUD, fullscreen popover, and resolution submenu stay stable", delegate {
            using (var form = new LauncherWindow()) {
                form.SetSession("Setup required", false, false); Test.Assert(!form.DockShowsPrimary && !form.StageIsBooting, "setup dock wrong");
                form.SetSession("Not connected", false, true); Test.Assert(!form.DockShowsPrimary && !form.StageIsBooting, "disconnected dock/corner wrong");
                form.SetSession("Connecting...", false, true); Test.Assert(form.StageIsBooting && !form.DockShowsPrimary, "booting dock/corner wrong");
                form.SetSession("Connected", true, true); Test.Assert(form.DockShowsPrimary && !form.StageIsBooting, "connected dock/corner wrong");
                form.SetQuickApps(new[] { new AgentApp { Id = "a", Name = "Chrome", Path = @"C:\chrome.exe" }, new AgentApp { Id = "b", Name = "Steam", Path = @"C:\steam.exe" } }, "");
                Test.Assert(form.QuickAppCount == 2, "quick apps count wrong");

                form.ShowInTaskbar = false; form.StartPosition = FormStartPosition.Manual; form.Location = new Point(80, 80);
                form.Show(); Application.DoEvents();
                // These actions update the overlays synchronously. Pumping unrelated global clicks
                // between the action and assertion can dismiss the menu under test.
                FindButton(form, "Session").PerformClick();
                Test.Assert(form.CornerHudVisible && form.PillDockVisible, "corner/dock hidden in View-Only");
                form.SetInputMode(ViewerInputMode.Takeover); FindButton(form, "Session").PerformClick();
                Test.Assert(!form.CornerHudVisible && form.PillDockVisible, "corner HUD visible during Takeover");
                form.SetInputMode(ViewerInputMode.ViewOnly);
                Test.Assert(form.CornerHudVisible && form.MorePopoverVisible, "corner HUD did not reappear");

                // Clicking Resolution twice keeps the same submenu open.
                var menu = (MorePopoverForm)Array.Find(form.OwnedForms, f => f is MorePopoverForm);
                var dropdown = (DropdownForm)Array.Find(form.OwnedForms, f => f is DropdownForm);
                form.SetDisplayResolution(3840, 2160, 150);
                form.SetResolutionOptions(ResolutionPresets.FromLines(new[] { "3840x2160x150 4k full", "3840x2160x200 4k mini" }));
                FindButton(form, "Session").PerformClick();
                FindButton(form, "Session").PerformClick();
                Test.Assert(menu.ResolutionName == "4k full", "150% preset name ignored");
                form.SetDisplayResolution(3840, 2160, 200);
                Test.Assert(menu.ResolutionName == "4k mini", "scale change did not update preset name");
                form.SetDisplayResolution(1920, 1080, 100);
                Test.Assert(menu.ResolutionName == "1920×1080", "unmatched resolution mislabeled");
                int hides = 0;
                dropdown.VisibleChanged += delegate { if (!dropdown.Visible) hides++; };
                Rectangle row = menu.ResolutionRowBoundsScreen();
                Point pt = menu.PointToClient(new Point(row.Left + row.Width / 2, row.Top + row.Height / 2));
                var coords = new IntPtr((pt.Y << 16) | pt.X);
                Action click = () => { Win32.SendMessage(menu.Handle, 0x0201, new IntPtr(1), coords); Win32.SendMessage(menu.Handle, 0x0202, IntPtr.Zero, coords); };
                click(); Test.Assert(dropdown.IsOpen, "first click did not open submenu");
                click(); Test.Assert(dropdown.IsOpen && hides == 0, "second click dismissed or rebuilt submenu");

                form.SetResolutionOptions(ResolutionPresets.FromLines(new[] { "1920x1080x100 Work" }));
                Test.Assert(dropdown.IsOpen && dropdown.EntryCount == 3 && menu.ResolutionName == "Work", "open preset menu did not refresh");
                form.SetFullscreen(true); FindButton(form, "Session").PerformClick();
                Test.Assert(form.IsFullscreen && form.PillDockVisible && form.MorePopoverVisible && form.PillDockBounds.Top < form.Top + form.Height / 4 && form.MorePopoverBounds.Top >= form.PillDockBounds.Bottom, "fullscreen top pill/popover placement wrong");
                form.SetFullscreen(false);
                form.ClosePopovers();
                FindButton(form, "Session").PerformClick();
                int opened = 0;
                form.TroubleshootRequested += delegate { opened++; };
                var second = new IntPtr(coords.ToInt64() + ((long)Theme.Px(34, Theme.Scale(form)) << 16));
                Win32.SendMessage(menu.Handle, 0x0201, new IntPtr(1), second);
                Win32.SendMessage(menu.Handle, 0x0202, IntPtr.Zero, second);
                Test.Assert(opened == 1 && !form.MorePopoverVisible, "session menu did not open troubleshooting");
                form.Close();
            }
        });
        check("HUD rendering: DirectWrite HudText, Gaussian HudShadow, WiggleKinematics, NoticeToastForm, and PointFromLParam", delegate {
            using (var toast = new NoticeToastForm()) {
                toast.Configure("Position stability test", ToastKind.Confirmation);
                var posB = new Rectangle(-19500, -19480, 180, 32);
                toast.ShowOverlay(new Rectangle(-19500, -19500, 180, 32), 128, 1.5f);
                toast.ShowOverlay(posB, 255, 1.5f);
                Rectangle before = toast.OuterBounds; toast.RepaintLayered();
                Test.Assert(toast.OuterBounds == before && toast.ContentBounds == posB, "RepaintLayered shifted layered HUD bounds");
                toast.HideOverlay();
            }
            Test.Assert(!WiggleKinematics.Evaluate(0f, 1).IsActive && !WiggleKinematics.Evaluate(WiggleKinematics.DurationMs, 1).IsActive, "wiggle should rest at endpoints");
            float peak1 = 0f, maxY1 = 0f, maxS1 = 1f, peak3 = 0f, maxY3 = 0f, maxS3 = 1f;
            for (int ms = 4; ms < WiggleKinematics.DurationMs; ms += 4) {
                TakeoverNudge n1 = WiggleKinematics.Evaluate(ms, 1), n3 = WiggleKinematics.Evaluate(ms, 3);
                if (Math.Abs(n1.AngleDeg) > peak1) peak1 = Math.Abs(n1.AngleDeg);
                if (n1.OffsetY > maxY1) maxY1 = n1.OffsetY;
                if (n1.Scale > maxS1) maxS1 = n1.Scale;
                if (Math.Abs(n3.AngleDeg) > peak3) peak3 = Math.Abs(n3.AngleDeg);
                if (n3.OffsetY > maxY3) maxY3 = n3.OffsetY;
                if (n3.Scale > maxS3) maxS3 = n3.Scale;
            }
            Test.Assert(peak1 > 8.2f && peak1 <= 9.05f && maxY1 >= 1.4f && maxS1 >= 1.028f && peak3 > peak1 + 5f && maxY3 > maxY1 && maxS3 > maxS1 && WiggleKinematics.AmplitudeForHit(100) <= 26.01f, "wiggle kinematics out of spec");

            SizeF sz = HudText.Measure("Takeover", HudFontStyle.Semibold, 12.5f);
            Test.Assert(sz.Width > 30f && sz.Height > 10f, "HudText.Measure invalid: " + sz);
            using (var dib = new HudCanvas(120, 40)) {
                using (var g = Graphics.FromImage(dib.Bitmap)) g.Clear(Color.Transparent);
                HudText.DrawBatch(dib, new[] { new HudTextCall { Text = "Takeover", Style = HudFontStyle.Semibold, CssPx = 12.5f, Color = Color.FromArgb(205, 214, 244), LogicalRect = new RectangleF(8, 4, 100, 30), HAlign = StringAlignment.Near, VAlign = StringAlignment.Center } }, 1.5f, 0f, 0f);
                int solid = 0;
                for (int y = 0; y < dib.Height; y++) for (int x = 0; x < dib.Width; x++) if (dib.Bitmap.GetPixel(x, y).A > 160) solid++;
                Test.Assert(solid > 20, "HudText rendered too few pixels: " + solid);
            }
            using (var bmp = new Bitmap(140, 120, PixelFormat.Format32bppPArgb)) {
                using (var g = Graphics.FromImage(bmp)) { g.Clear(Color.Transparent); g.TranslateTransform(36f, 24f); HudShadow.DrawRounded(g, new RectangleF(0f, 0f, 68f, 44f), 22f, 8f, 18f, 140); }
                Test.Assert(bmp.GetPixel(70, 46).A == 0, "HudShadow bled into glass interior");
                int prev = bmp.GetPixel(70, 70).A; Test.Assert(prev > 40 && prev < 140, "unexpected peak shadow alpha: " + prev);
                for (int y = 71; y < 118; y++) { int cur = bmp.GetPixel(70, y).A; Test.Assert(cur <= prev + 1 && prev - cur <= 18, "shadow banding at y=" + y); prev = cur; }
                Test.Assert(bmp.GetPixel(70, 119).A == 0, "HudShadow clipped at bottom edge");
            }
            long raw = ((long)unchecked((ushort)(short)-10) << 16) | unchecked((ushort)(short)-200);
            Point decoded = Win32.PointFromLParam(new IntPtr(raw));
            Test.Assert(decoded.X == -200 && decoded.Y == -10, "PointFromLParam wrong: " + decoded);
        });
        check("AgentRpcQueue preserves operation kind across queued QuickApp launch and refresh", delegate {
            var queue = new AgentRpcQueue();
            Test.Assert(queue.TryBegin(AgentOperation.Host(new AgentRequest { Command = "STATUS" }, true)), "initial STATUS failed");
            Test.Assert(!queue.TryBegin(AgentOperation.QuickAppsRefresh()) && !queue.TryBegin(AgentOperation.QuickAppLaunch("app-1"))
                && !queue.TryBegin(AgentOperation.QuickAppsRefresh()) && !queue.TryBegin(AgentOperation.Host(new AgentRequest { Command = "STATUS" }, true)), "queue priority wrong");
            AgentOperation next = queue.Finish();
            Test.Assert(next != null && next.Kind == AgentOpKind.QuickAppLaunch && next.Request.AppId == "app-1" && !queue.IsBusy, "queued launch lost");
            Test.Assert(queue.TryBegin(AgentOperation.Host(new AgentRequest { Command = "STATUS" }, true)) && !queue.TryBegin(AgentOperation.QuickAppsRefresh()), "refresh queue failed");
            Test.Assert(queue.Finish()?.Kind == AgentOpKind.QuickAppsRefresh, "queued refresh dropped");
            queue.DeferAutoStart(); queue.ClearPending();
            Test.Assert(!queue.TakeAutoStart() && ReferenceEquals(LauncherPolicy.LocalOnlySnapshot(), LauncherPolicy.LocalOnlySnapshot()), "ClearPending or snapshot cache wrong");
        });
        check("Troubleshoot refreshes the live desktop before accepting reconnect", delegate {
            using (var root = Test.Temp("troubleshoot")) {
                uint child = 7;
                var model = new Troubleshooting(root, root.Root + @"\startup.lnk", @"Software\Annex.Tests\" + Guid.NewGuid().ToString("N"),
                    id => new AgentReply { Status = new HostSnapshot(HostState.Waiting, "PONG", 0) });
                using (var panel = new TroubleshootWindow(model, () => child)) {
                    panel.StartPosition = FormStartPosition.Manual;
                    panel.Location = new Point(-18000, -18000);
                    panel.Show();
                    Button ReadyButton(string text)
                    {
                        var timer = System.Diagnostics.Stopwatch.StartNew();
                        while (timer.ElapsedMilliseconds < 3000) {
                            Application.DoEvents();
                            var found = Test.Find<Button>(panel, b => b.Text == text && b.Visible && b.Enabled);
                            if (found != null) return found;
                            System.Threading.Thread.Sleep(10);
                        }
                        throw new TimeoutException(text);
                    }
                    var reconnect = ReadyButton("Reconnect");
                    child = 9;
                    reconnect.PerformClick();
                    Test.Assert(panel.ReconnectTarget == 0 && panel.Visible, "reconnected a new session without review");
                    ReadyButton("Check again").PerformClick();
                    ReadyButton("Reconnect").PerformClick();
                    Test.Assert(panel.ReconnectTarget == 9, "reconnect lost the refreshed session");
                }
            }
        });
        check("Dock tips stay clear of menus below the toolbar", delegate {
            var area = new Rectangle(-1920, 0, 1920, 1080);
            var dock = new Rectangle(-1154, 100, 388, 66);
            var label = new Size(85, 39);
            Point? normal = HudTip.DockTipLocation(dock, area, area.Right, label, 14);
            Test.Assert(normal == new Point(dock.Right + 14, 113), "windowed tip should sit beside the dock");
            foreach (int width in new[] { 85, 250 }) {
                Point? tip = HudTip.DockTipLocation(dock, area, dock.Right + 150, new Size(width, 39), 14);
                Test.Assert(tip?.X + width == dock.Left - 14, "tips should stay on the left when corner controls limit room");
            }
            dock.Y = 12;
            Point? side = HudTip.DockTipLocation(dock, area, area.Right, label, 14);
            Test.Assert(side.HasValue && side.Value.X > dock.Right && side.Value.Y + label.Height <= dock.Bottom, "fullscreen tip covered menu");
            dock.X = area.Right - dock.Width;
            Test.Assert(HudTip.DockTipLocation(dock, area, area.Right, label, 14)?.X < dock.Left - label.Width, "tip should fit to the left");
            Test.Assert(!HudTip.DockTipLocation(dock, dock, dock.Right, label, 14).HasValue, "tip should hide when no space remains");
        });
        check("Ready stage selects a named scale preset without starting the desktop", delegate {
            using (var form = new LauncherWindow()) {
                form.SetSession("Not connected", false, true);
                form.SetResolutionOptions(ResolutionPresets.FromLines(new[] { "3840x2160x150 4k full", "3840x2160x200 4k mini" }));
                form.SetDisplayResolution(3840, 2160, 200);
                bool started = false;
                form.StartDesktopRequested += delegate { started = true; };
                form.ResolutionSelected += preset => form.SetDisplayResolution(preset.Width, preset.Height, preset.Scale);
                form.Show(); Application.DoEvents();
                var stage = Test.Find<StagePanel>(form);
                var dropdown = (DropdownForm)Array.Find(form.OwnedForms, f => f is DropdownForm);
                Test.Assert(stage.StageSubtitle == "4k mini", "stage ignored scale");
                Rectangle r = stage.RectangleToClient(stage.ResolutionBoundsScreen);
                var coords = new IntPtr(((r.Top + r.Height / 2) << 16) | (r.Left + r.Width / 2));
                void ClickPreset()
                {
                    Win32.SendMessage(stage.Handle, 0x0201, new IntPtr(1), coords);
                    Win32.SendMessage(stage.Handle, 0x0202, IntPtr.Zero, coords);
                }
                ClickPreset();
                Test.Assert(dropdown.IsOpen && dropdown.EntryCount == 4, "preset menu missing");
                ClickPreset();
                Test.Assert(!dropdown.IsOpen, "preset toggle did not close");
                ClickPreset();
                dropdown.HandleKey(Keys.Down);
                dropdown.HandleKey(Keys.Enter);
                Test.Assert(!started && !dropdown.IsOpen && stage.StageSubtitle == "4k full", "preset change did not update stage");
            }
        });
        check("DropdownForm handles keyboard navigation", delegate {
            using (var dd = new DropdownForm()) {
                int picked = 0;
                dd.Open(new[] {
                    new DropdownEntry { Label = "Disabled row", Enabled = false, OnClick = () => picked = 99 },
                    new DropdownEntry { Label = "1280 \u00D7 720", Meta = "720p", OnClick = () => picked = 1 },
                    new DropdownEntry { Label = "1920 \u00D7 1080", Meta = "1080p", Checked = true, OnClick = () => picked = 2 }
                }, new Rectangle(-19000, -19000, 200, 30), false, 200f, 1f);
                Test.Assert(dd.IsOpen && dd.EntryCount == 3 && dd.HandleKey(Keys.Down) && dd.HandleKey(Keys.Enter) && picked == 1 && !dd.IsOpen, "dropdown keyboard activation failed");
                dd.Open(new[] { new DropdownEntry { Label = "1280 \u00D7 720", Meta = "720p" } }, new Rectangle(-19000, -19000, 200, 30), false, 200f, 1f);
                Test.Assert(dd.IsOpen && dd.HandleKey(Keys.Left) && !dd.IsOpen, "Left key did not close dropdown");
            }
        });
        check("ShowGuidance preserves Signing out booting state and long guidance without premature truncation", delegate {
            using (var form = new LauncherWindow()) {
                form.SetSession("Connected", true, true);
                form.ShowGuidance("Signing out...", "Closing the Annex desktop and the apps running in it.");
                Test.Assert(form.StageIsBooting && form.StageTitleText == "Signing out Annex desktop", "Signing out title lost");
                form.SetEnding(true); form.SetDisplayResolution(1920, 1080);
                Test.Assert(form.StageIsBooting && form.StageTitleText == "Signing out Annex desktop", "SetEnding/UpdateActions clobbered Signing out");

                form.SetEnding(false); form.SetSession("Sign-in failed", false, true);
                string longGuidance = "  Windows rejected this password for the child desktop. Check your local Windows password or switch away from Hello-only sign-in before retrying.  ";
                form.ShowGuidance("That password didn't work", longGuidance);
                form.SetBusy(false);
                Test.Assert(!form.StageIsBooting && form.StageTitleText == "That password didn't work" && form.StageSubtitleText == longGuidance.Trim() && form.StageSubtitleText.Length > 100, "long guidance clobbered or truncated");
                form.ShowGuidance("Account locked for now", new string('x', 350));
                Test.Assert(form.StageSubtitleText.Length <= 280 && form.StageSubtitleText.EndsWith("...", StringComparison.Ordinal), "oversized guidance not capped");
            }
        });
        check("ResolutionPresets, display aspect shaping, AnnexDialog.BuildPairing, and BuildCustomResolution", delegate {
            DisplaySettings scaled = DisplaySettings.Parse("1280x720x150");
            Test.Assert(scaled.Format() == "1280x720x150" && Math.Abs(scaled.AspectRatio - (16.0 / 9.0)) < 0.001 && DisplaySettings.Parse("2560x1440xAuto").Format() == "2560x1440xAuto", "display preset formatting wrong");

            ResolutionPreset[] options = ResolutionPresets.FromLines(new[] { "1920x1080x100", "1920x1080x125", "1920x1080xAuto" });
            Test.Assert(ResolutionPresets.FindActive(options, 1920, 1080, 125) == options[1]
                && ResolutionPresets.FindActive(options, 1920, 1080, DisplaySettings.AutoScale) == options[2]
                && ResolutionPresets.FindActive(options, 1920, 1080, 150) == null
                && ResolutionPresets.FindActive(options, 1280, 720, 125) == null, "wrong preset checked");
            ResolutionPreset[] parsed = ResolutionPresets.FromLines(new[] { "2560x1600x100", "2560 \u00d7 1080x100", "1600x1200x100 Retro", "1080x1920x100", "2560x1600x100 Duplicate", "3840x2160x100" });
            Test.Assert(parsed.Length == 5 && parsed[0].DisplayTag == "16:10" && parsed[1].DisplayTag == "21:9" && parsed[2].DisplayTag == "Retro" && parsed[3].DisplayTag == "9:16" && parsed[4].DisplayTag == "4K", "preset parsing mismatch");

            using (var form = new LauncherWindow()) {
                form.SetDisplayResolution(2560, 1600); Test.Assert(Math.Abs((double)form.ClientSize.Width / form.ClientSize.Height - 1.6) < 0.03, "16:10 ratio wrong");
                form.SetDisplayResolution(2560, 1080); Test.Assert(Math.Abs((double)form.ClientSize.Width / form.ClientSize.Height - 2560.0 / 1080.0) < 0.05, "21:9 ratio wrong");
                form.SetDisplayResolution(1080, 1920); Test.Assert(form.ClientSize.Height > form.ClientSize.Width, "portrait ratio wrong");
                form.ShowInTaskbar = false; form.StartPosition = FormStartPosition.Manual; form.Location = new Point(80, 80); form.Show(); Application.DoEvents();
                form.SetDisplayResolution(1600, 1200); Test.Assert(Math.Abs((double)form.ClientSize.Width / form.ClientSize.Height - 4.0 / 3.0) < 0.03, "live 4:3 reshape wrong");
                form.Close();
            }
            string guide = LauncherPolicy.PairingInstructions("gaming-pc", new HostSnapshot(HostState.Running, "running", 48989));
            using (Form dialog = AnnexDialog.BuildPairing("Moonlight Pairing Steps", guide)) {
                PairingSteps steps = FindSteps(dialog);
                Test.Assert(steps != null && steps.Steps.Length == 4 && steps.Height >= 100 && steps.Bottom < dialog.ClientSize.Height && dialog.AcceptButton != null && dialog.CancelButton != null, "BuildPairing layout invalid");
            }
            using (Form dialog = AnnexDialog.BuildCustomResolution(1920, 1080, ResolutionPresets.FormatAspectRatio, out Func<CustomResolutionResult> read)) {
                var wBox = (TextBox)dialog.Controls.Find("CustomWidthBox", true)[0];
                var hBox = (TextBox)dialog.Controls.Find("CustomHeightBox", true)[0];
                var preview = (Label)dialog.Controls.Find("CustomRatioPreview", true)[0];
                Control apply = dialog.Controls.Find("ApplyCustomButton", true)[0];
                Test.Assert(apply.Enabled && preview.Text.Contains("16:9"), "initial custom resolution preview invalid");
                wBox.Text = "2560x1600";
                CustomResolutionResult res = read();
                Test.Assert(wBox.Text == "2560" && hBox.Text == "1600" && apply.Enabled && preview.Text.Contains("16:10") && res != null && res.Width == 2560 && res.Height == 1600 && res.SaveToPresets, "WxH paste split failed");
                wBox.Text = "50";
                Test.Assert(!apply.Enabled && read() == null, "out-of-range width enabled Apply");
            }
        });
    }

    public sealed class InputSettings { public int KeyboardHookMode { get; set; } }
    public sealed class InputClient
    {
        public InputSettings SecuredSettings2 { get; } = new InputSettings();
        public int Connections { get; private set; }
        public void Connect() { if (SecuredSettings2.KeyboardHookMode != 1) throw new Exception("Connect before keyboard routing"); Connections++; SecuredSettings2.KeyboardHookMode = 0; }
    }
    public sealed class UnsupportedInputClient { public void Connect() { } }
}
