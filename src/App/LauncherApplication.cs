using System;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;
using Annex.Platform;
using Annex.Core;
using Annex.Hud;

namespace Annex.App
{
    sealed class LauncherApplication : IDisposable
    {
        readonly string root;
        readonly LauncherWindow window;
        readonly ViewerCursor viewerCursor;
        readonly AgentClient client;
        readonly SessionRequestGate requests = new SessionRequestGate();
        readonly HostAutoStartPolicy autoStart = new HostAutoStartPolicy();
        readonly AgentRpcQueue rpc = new AgentRpcQueue();
        readonly System.Collections.Generic.Dictionary<string, string> preconnectHostIds = new System.Collections.Generic.Dictionary<string, string>(StringComparer.Ordinal);
        readonly Stopwatch clock = Stopwatch.StartNew();
        readonly Timer timer = new Timer { Interval = 2000 };
        // Cheap 250 ms check of the viewer state only, so a dropped desktop is covered before the RDP control paints white.
        readonly Timer watch = new Timer { Interval = 250 };
        readonly NotifyIcon tray;
        readonly ContextMenuStrip menu = new ContextMenuStrip();
        readonly ToolStripMenuItem showItem, minimizeItem, reconnectItem, forgetPasswordItem, endSessionItem, exitItem;
        readonly Icon ownedIcon, ownedTrayIcon;
        RdpBox rdp;
        dynamic ocx;
        RdpScaleSettings scale;
        AxHost.ConnectionPointCookie disconnectEvents;
        SessionPhase phase;
        int disconnectReason;
        int modalDepth;
        string password;
        string graphicsNotice;
        string selection = "";
        AgentHost[] knownHosts = Array.Empty<AgentHost>();
        AgentApp[] knownApps = Array.Empty<AgentApp>();
        AppWindow appWindow;
        bool explicitExit, settingUp, installing, loginComplete, trayBalloonShown;
        HostSnapshot host = new HostSnapshot(HostState.Waiting, "Start the Annex desktop to check its Sunshine instance.", 0);

        uint ActiveChild { get { var live = phase as SessionPhase.Connected; return live != null ? live.Child : 0; } }
        bool AgentStarting { get { var live = phase as SessionPhase.Connected; return live != null && clock.ElapsedMilliseconds - live.ChildSince < 60000; } }

        sealed class ModalScope : IDisposable
        {
            readonly LauncherApplication app;
            bool disposed;
            public ModalScope(LauncherApplication app) { this.app = app; app.modalDepth++; }
            public void Dispose() { if (!disposed) { disposed = true; app.modalDepth--; } }
        }
        ModalScope EnterModal() { return new ModalScope(this); }

        public LauncherApplication(string baseDirectory)
        {
            root = baseDirectory; client = new AgentClient(root); window = new LauncherWindow(false);
            viewerCursor = new ViewerCursor(window, root, FocusedChild, () => rdp.RectangleToScreen(rdp.ClientRectangle));
            ownedIcon = Program.LoadAppIcon();
            ownedTrayIcon = Program.LoadSmallIcon(ownedIcon);
            Icon icon = ownedIcon ?? SystemIcons.Application;
            window.Icon = icon; Theme.AppIcon = icon;
            tray = new NotifyIcon { Icon = ownedTrayIcon ?? icon, Visible = true, Text = "Annex" };
            menu.Renderer = Theme.MenuRenderer();
            showItem = new ToolStripMenuItem("Show Annex", null, delegate { Show(); });
            minimizeItem = new ToolStripMenuItem("Minimize to tray", null, delegate { MinimizeToTray(); });
            reconnectItem = new ToolStripMenuItem("Reconnect", null, delegate { Reconnect(); });
            forgetPasswordItem = new ToolStripMenuItem("Forget saved password", null, delegate {
                bool cleared = Program.ClearPassword();
                password = null;
                try { if (ocx != null) ocx.AdvancedSettings2.ClearTextPassword = ""; } catch { }
                tray.ShowBalloonTip(2000, "Annex", cleared ? "Saved password removed. It will be requested next time you launch." : "Could not remove cred.bin. Check its file permissions and launcher.log.", cleared ? ToolTipIcon.Info : ToolTipIcon.Error);
            });
            endSessionItem = new ToolStripMenuItem("End session (closes games)", null, delegate { EndSession(); });
            // Close after the tray menu has finished closing, not from inside its click.
            exitItem = new ToolStripMenuItem("Exit Annex (ends session)", null, delegate {
                explicitExit = true;
                if (!window.IsDisposed) {
                    if (window.IsHandleCreated) window.BeginInvoke(new Action(window.Close));
                    else window.Close();
                }
            });
            menu.Items.AddRange(new ToolStripItem[] {
                showItem,
                minimizeItem,
                reconnectItem,
                new ToolStripSeparator(),
                forgetPasswordItem,
                endSessionItem,
                exitItem
            });
            menu.Opening += (s, e) => {
                if (window.IsDisposed || phase == null) { e.Cancel = true; return; }
                bool hidden = window.ParkedInTray || !window.Visible || window.WindowState == FormWindowState.Minimized;
                showItem.Visible = hidden;
                minimizeItem.Visible = !hidden;
                reconnectItem.Enabled = phase.Kind != PhaseKind.SetupRequired && phase.Kind != PhaseKind.Prompting && !phase.IsEnding && (State() != 0 || phase.Kind == PhaseKind.Reconnecting);
                endSessionItem.Enabled = !phase.IsEnding && (StillConnected(ActiveChild) || Program.FindUserChildSessions().Length > 0);
                forgetPasswordItem.Enabled = File.Exists(Path.Combine(root, "cred.bin")) || password != null;
            };
            tray.ContextMenuStrip = menu; tray.DoubleClick += delegate { Show(); };
            window.ConnectRequested += delegate { Connect(); };
            window.CancelConnectRequested += delegate { CancelConnect(); };
            window.ReconnectRequested += delegate { Reconnect(); };
            window.InputModeChanged += allow => { if (ocx != null && State() == 1) RdpInputSettings.Apply(ocx, allow); };
            window.StartHostRequested += delegate { StartHost(); };
            window.StopHostRequested += delegate {
                uint target = ActiveChild;
                if (!string.IsNullOrEmpty(selection) && selection != HostSelection.NoneId && StillConnected(target)) {
                    autoStart.Suppress(target, selection);
                    DispatchAgent(AgentOperation.Host(new AgentRequest { Command = "STOP_HOST", SelectionId = selection }, false));
                }
            };
            window.SettingsRequested += delegate {
                string url = LauncherPolicy.SettingsUrl(host);
                if (url != null && StillConnected(ActiveChild) && TryOpen(url))
                    window.SetNotice(LauncherPolicy.SettingsFeedback(false));
            };
            window.SetupRequested += delegate { SetupRepair(); };
            window.RefreshHostsRequested += delegate {
                var live = phase as SessionPhase.Connected;
                if (live != null) live.SyncedNoneChild = 0;
                DispatchAgent(AgentOperation.Host(new AgentRequest { Command = "STATUS" }, false));
            };
            window.HostSelected += id => {
                requests.Select(id);
                selection = id;
                if (id == HostSelection.NoneId) {
                    try { HostSelectionStore.Save(Path.Combine(root, "host-selection.txt"), HostSelection.NoneId); }
                    catch (Exception ex) { AppLog.Write("save none selection: " + ex.Message); }
                    host = LauncherPolicy.LocalOnlySnapshot();
                    window.SetDiscovery(new AgentReply { SelectionId = HostSelection.NoneId, Status = host, Hosts = knownHosts });
                } else if (!StillConnected(ActiveChild)) {
                    string installId;
                    if (preconnectHostIds.TryGetValue(id, out installId)) {
                        try { HostSelectionStore.Save(Path.Combine(root, "host-selection.txt"), installId); }
                        catch (Exception ex) { AppLog.Write("save host selection: " + ex.Message); }
                    }
                    host = new HostSnapshot(HostState.Waiting, "Start the Annex desktop to run this streaming host.", 0);
                    window.SetDiscovery(new AgentReply { SelectionId = id, Status = host, Hosts = knownHosts });
                }
                if (StillConnected(ActiveChild))
                    DispatchAgent(AgentOperation.Host(new AgentRequest { Command = "SELECT_HOST", SelectionId = id }, false));
            };
            window.ResolutionSelected += (w, h) => ApplyDisplayPreset(w, h);
            window.ResolutionMenuOpening += delegate { RefreshResolutionOptions(); };
            window.CustomResolutionRequested += delegate { PromptCustomResolution(); };
            window.EditResolutionsRequested += delegate { EditResolutionPresets(); };
            window.BrowseHostRequested += delegate { BrowseHost(); };
            window.OpenAppRequested += delegate { OpenApps(); };
            window.QuickAppsRequested += delegate { RefreshQuickApps(); };
            window.QuickAppLaunchRequested += id => LaunchQuickApp(id);
            window.InstallRequested += name => {
                if (name == "Sunshine" && File.Exists(Path.Combine(root, "scripts", "install-sunshine.ps1"))) { InstallSunshine(); return; }
                string url = name == "Sunshine" ? "https://github.com/LizardByte/Sunshine/releases" : name == "Apollo" ? "https://github.com/ClassicOldSong/Apollo/releases" : null;
                if (url != null) TryOpen(url);
            };
            window.EndSessionRequested += delegate { EndSession(); };
            window.MinimizeRequested += delegate { MinimizeToTray(); };
            window.Resize += delegate {
                if (window.WindowState != FormWindowState.Minimized) return;
                window.WindowState = FormWindowState.Normal;
                MinimizeToTray();
            };
            window.FormClosing += (s, e) => {
                if (!phase.IsEnding && e.CloseReason == CloseReason.UserClosing) {
                    bool hasSession = State() != 0 || ActiveChild != 0 || Program.FindUserChildSessions().Length > 0;
                    if (hasSession && !explicitExit) {
                        if (window.ParkedInTray) window.RestoreFromTray();
                        bool confirmExit;
                        using (EnterModal())
                            confirmExit = AnnexDialog.Ask(window, "Close Annex and end desktop?", "This signs out the Annex desktop and closes its apps. Unsaved changes will be lost. To keep the desktop running, minimize Annex to the tray.", "End desktop & exit", "Cancel", true);
                        if (!confirmExit) { e.Cancel = true; return; }
                    }
                }
                phase = SessionPhase.Exiting;
                requests.Close(); rpc.ClearPending(); timer.Stop(); watch.Stop(); tray.Visible = false;
                // Capture a privacy-safe pre-blurred backdrop while still visible, then hide UI and trigger
                // a single-wave non-blocking child logoff (skipping separate ocx.Disconnect first so Windows
                // tears down the session and RdpIdd together instead of firing two separate PnP disruption waves).
                CaptureBackdropSnapshot();
                try { window.HideHudForExit(); window.Hide(); } catch { }
                int loggedOff = 0;
                try { loggedOff = Program.LogoffAllUserChildSessions(false); } catch (Exception ex) { AppLog.Write("exit cleanup: " + ex.Message); }
                if (loggedOff == 0) {
                    try { if (State() != 0) ocx.Disconnect(); } catch { }
                }
                DisposeRdp();
            };
            window.Shown += delegate {
                DiscoverBeforeConnect();
                if (phase.Kind == PhaseKind.Idle && State() == 0 && Program.LoadPassword() != null)
                    window.BeginInvoke(new Action(Connect));
            };
            watch.Tick += delegate {
                switch (phase.Kind) {
                    case PhaseKind.Connected: {
                        var live = (SessionPhase.Connected)phase;
                        int st = State();
                        if (live.ViewerShown && st != 1) {
                            live.ViewerShown = false;
                            loginComplete = false;
                            window.ShowGuidance("One moment...", "Checking the Annex desktop.");
                        } else if (!live.ViewerShown && st == 1 && IsViewerReadyToReveal(live, clock.ElapsedMilliseconds)) {
                            RevealConnectedViewer(live);
                        }
                        break;
                    }
                    case PhaseKind.Reconnecting: {
                        var rec = (SessionPhase.Reconnecting)phase;
                        if (rec.UserInitiated && State() == 0 && clock.ElapsedMilliseconds >= rec.ReadyAt && modalDepth == 0)
                            Connect();
                        break;
                    }
                }
                viewerCursor.Poll(clock.ElapsedMilliseconds);
            };
            timer.Tick += delegate { long t = clock.ElapsedMilliseconds; Poll(); long took = clock.ElapsedMilliseconds - t; if (took > 300) AppLog.Write("slow poll: " + took + " ms"); };
            DisplaySettings initialDisplay = LoadDisplaySettings();
            RefreshResolutionOptions();
            window.SetDisplayResolution(initialDisplay.Width, initialDisplay.Height);
            window.SetBackdropPath(BackdropPath());
            string rememberedHost = HostSelectionStore.Load(Path.Combine(root, "host-selection.txt"));
            if (rememberedHost == HostSelection.NoneId) {
                selection = HostSelection.NoneId;
                host = LauncherPolicy.LocalOnlySnapshot();
                window.SetDiscovery(new AgentReply { SelectionId = HostSelection.NoneId, Status = host });
            }
            bool enabled;
            bool known = Win32.ChildSessionsEnabled(out enabled);
            bool setupReady = known && enabled;
            phase = setupReady ? SessionPhase.Idle : SessionPhase.SetupRequired;
            var account = SignInAccount.Current(); bool gpu = HardwareGraphics.Enabled();
            AppLog.Write("start: " + WindowsVersion() + ", child sessions " + (known ? enabled.ToString() : "unknown") + ", hardware graphics policy " + gpu + ", Microsoft account " + account.MicrosoftAccount + ", Hello-only sign-in " + account.PasswordlessOnly + ", helper startup disabled " + AgentStartup.Disabled());
            if (RdpGraphicsHealth.IsPoolRestricted()) AppLog.Write(RdpGraphicsHealth.WarningMessage);
            if (setupReady && !gpu) { graphicsNotice = "The Annex desktop may be drawn without your graphics card (slow on Windows 10). Choose Setup / repair to fix it."; window.SetNotice(graphicsNotice); }
            if (setupReady && Program.FindUserChildSessions().Length > 0) {
                window.SetOrphanedSession(true);
                window.SetNotice("An existing background desktop session was detected. Choose Start desktop to attach or End session to close it.");
            }
            if (!setupReady) {
                window.SetSession("Setup required", known ? "Windows child sessions are not enabled yet." : "Windows could not report child-session support. Check launcher.log.", false, false);
                window.ShowGuidance("One-time desktop setup", "Run scripts\\setup.ps1 once: it enables the Windows Annex desktop and registers the Annex helper. Setup / repair re-applies the Windows settings later. Windows may ask for administrator approval. A streaming host is optional.");
                window.SetHost(new HostSnapshot(HostState.Waiting, "A streaming host is optional. Set up Windows, then start the desktop.", 0));
            }
        }

        // Environment.OSVersion reports 6.2 without a compatibility manifest; the registry has the real build.
        static string WindowsVersion()
        {
            try {
                const string key = @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion";
                string build = Microsoft.Win32.Registry.GetValue(key, "CurrentBuild", "") as string ?? "";
                int number; int.TryParse(build, NumberStyles.Integer, CultureInfo.InvariantCulture, out number);
                return "Windows " + (number >= 22000 ? "11" : "10") + " " + Microsoft.Win32.Registry.GetValue(key, "EditionID", "") + " " + Microsoft.Win32.Registry.GetValue(key, "DisplayVersion", "") + " build " + build + "." + Microsoft.Win32.Registry.GetValue(key, "UBR", "");
            } catch (Exception) { return Environment.OSVersion.VersionString; }
        }
        public int Run() {
            timer.Start(); watch.Start();
            try { Application.Run(window); }
            // A menu that WinForms still tracks after the window closed must not turn a normal exit into an error.
            catch (ObjectDisposedException ex) { if (!window.IsDisposed) throw; AppLog.Write("ignored after close: " + ex.Message.Split('\n')[0]); }
            return 0;
        }
        void Show() { window.RestoreFromTray(); }
        void MinimizeToTray()
        {
            if (window.ParkedInTray) return;
            window.ParkToTray();
            if (!trayBalloonShown) {
                trayBalloonShown = true;
                tray.ShowBalloonTip(1500, "Annex", "Still attached in the background. Double-click the tray icon to restore the viewer.", ToolTipIcon.Info);
            }
        }
        bool TryOpen(string target)
        {
            try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); return true; }
            catch (Exception ex) { AppLog.Write("open failed: " + ex.Message); window.SetNotice("Could not open it: " + ex.Message + ". Copy the displayed URL and open it manually."); return false; }
        }
        int State()
        {
            try { return ocx == null ? 0 : (int)ocx.Connected; }
            catch (Exception ex) { AppLog.Write("RDP state: " + ex.Message); return 0; }
        }
        bool StillConnected(uint session)
        {
            if (phase.Kind != PhaseKind.Connected || session == 0 || State() != 1) return false;
            uint actual;
            return Win32.WTSGetChildSessionId(out actual) && actual == session && PeerIdentity.IsTarget(actual, (uint)NativeProcess.CurrentSession(), Win32.WTSGetActiveConsoleSessionId());
        }
        uint FocusedChild()
        {
            return phase is SessionPhase.Connected live && live.ViewerShown && modalDepth == 0
                && window.InputMode == ViewerInputMode.Takeover && !window.ParkedInTray
                && rdp != null && rdp.Visible && rdp.ContainsFocus && Win32.GetForegroundWindow() == window.Handle
                ? live.Child : 0;
        }

        void DisposeRdp()
        {
            viewerCursor.Stop();
            if (disconnectEvents != null) {
                try { disconnectEvents.Disconnect(); } catch { }
                disconnectEvents = null;
            }
            if (rdp != null) {
                try { if (!window.IsDisposed) window.DetachViewer(rdp); rdp.Dispose(); } catch { }
                rdp = null; ocx = null; scale = null;
            }
        }
        DisplaySettings LoadDisplaySettings()
        {
            DisplaySettings display = DisplaySettings.Parse(null);
            try {
                string path = Path.Combine(root, "display.cfg");
                if (File.Exists(path)) display = DisplaySettings.Parse(File.ReadAllText(path));
            } catch (Exception ex) { AppLog.Write("display.cfg: " + ex.Message); }
            return display;
        }
        string ResolutionsPath() { return Path.Combine(root, "resolutions.cfg"); }
        void RefreshResolutionOptions()
        {
            ResolutionPreset[] presets = ResolutionPresets.Load(ResolutionsPath());
            var options = new ResolutionOption[presets.Length];
            for (int i = 0; i < presets.Length; i++) {
                options[i] = new ResolutionOption {
                    Width = presets[i].Width,
                    Height = presets[i].Height,
                    Label = presets[i].Label,
                    Meta = presets[i].DisplayTag
                };
            }
            window.SetResolutionOptions(options);
        }
        void PromptCustomResolution()
        {
            if (phase.IsEnding || window.IsDisposed) return;
            DisplaySettings current = LoadDisplaySettings();
            CustomResolutionResult chosen;
            using (EnterModal())
                chosen = AnnexDialog.PromptResolution(window, current.Width, current.Height, ResolutionPresets.FormatAspectRatio);
            if (chosen == null || phase.IsEnding || window.IsDisposed) return;
            if (chosen.SaveToPresets) {
                try {
                    ResolutionPresets.AppendIfMissing(ResolutionsPath(), chosen.Width, chosen.Height);
                    RefreshResolutionOptions();
                } catch (Exception ex) {
                    AppLog.Write("resolutions.cfg save: " + ex.Message);
                }
            }
            ApplyDisplayPreset(chosen.Width, chosen.Height);
        }
        void EditResolutionPresets()
        {
            string path = ResolutionsPath();
            try {
                ResolutionPresets.EnsureFile(path);
                if (TryOpen(path))
                    window.SetNotice("Edit resolutions.cfg and save — the resolution menu reloads automatically.");
            } catch (Exception ex) {
                AppLog.Write("resolutions.cfg open: " + ex.Message);
                window.SetNotice("Could not open resolutions.cfg: " + ex.Message);
            }
        }
        string BackdropPath() { return Path.Combine(root, "stage-backdrop.png"); }
        void CaptureBackdropSnapshot()
        {
            if (rdp == null || State() != 1 || !window.Visible || window.ParkedInTray) return;
            string path = BackdropPath();
            if (rdp.CaptureBlurredBackdrop(path)) {
                var live = phase as SessionPhase.Connected;
                if (live != null) live.LastBackdropAt = clock.ElapsedMilliseconds;
                window.SetBackdropPath(path);
            }
        }
        void ApplyDisplayPreset(int width, int height)
        {
            try {
                DisplaySettings updated = LoadDisplaySettings().WithResolution(width, height);
                File.WriteAllText(Path.Combine(root, "display.cfg"), updated.Format(), new System.Text.UTF8Encoding(false));
                window.SetDisplayResolution(updated.Width, updated.Height);
                if (State() == 1 && ocx != null) {
                    try {
                        uint desktopScale = updated.Scale > 0 ? (uint)updated.Scale : 100u;
                        // Proportional 96-DPI physical mm required by IMsRdpClient9::UpdateSessionDisplaySettings.
                        uint physW = (uint)Math.Max(10, Math.Min(10000, (int)Math.Round(updated.Width * 25.4 / 96.0)));
                        uint physH = (uint)Math.Max(10, Math.Min(10000, (int)Math.Round(updated.Height * 25.4 / 96.0)));
                        ocx.UpdateSessionDisplaySettings((uint)updated.Width, (uint)updated.Height, physW, physH, 0u, desktopScale, 100u);
                        if (rdp != null) rdp.RefreshSmartSizing();
                        window.SetNotice("Guest resolution updated to " + updated.Width + " × " + updated.Height + ".");
                        return;
                    } catch (Exception ex) {
                        AppLog.Write("in-place display update failed, reconnecting: " + ex.Message);
                    }
                }
                window.SetNotice("Guest resolution set to " + updated.Width + " × " + updated.Height + ".");
                if (State() != 0) Reconnect();
            } catch (Exception ex) { window.SetNotice("Could not save display.cfg: " + ex.Message); }
        }
        void CancelConnect()
        {
            if (phase.Kind != PhaseKind.Connecting && phase.Kind != PhaseKind.Reconnecting) return;
            try { if (State() != 0) ocx.Disconnect(); } catch { }
            ResetToDisconnectedUi("");
            phase = State() == 0 ? SessionPhase.Idle : SessionPhase.Canceling;
        }
        void Connect()
        {
            if (phase.Kind == PhaseKind.Connected) {
                Show();
                if (window.InputMode == ViewerInputMode.Takeover && rdp != null) rdp.FocusInput();
                return;
            }
            if (phase.Kind == PhaseKind.Canceling) {
                if (State() != 0) return;
                phase = SessionPhase.Idle;
            }
            if (!phase.CanConnect || State() != 0) return;

            bool reclaimedOrphan = phase is SessionPhase.Reconnecting && ((SessionPhase.Reconnecting)phase).ReclaimedOrphan;
            string account = Environment.MachineName + @"\" + Environment.UserName;
            if (password == null) password = Program.LoadPassword();
            bool unverified = false;
            if (password == null) {
                phase = SessionPhase.Prompting;
                string entered;
                using (EnterModal()) entered = Program.PromptPassword(window, account);
                if (phase.Kind != PhaseKind.Prompting || window.IsDisposed) return;
                if (entered == null) {
                    phase = SessionPhase.Idle;
                    window.SetNotice("Connection canceled. No Annex desktop was opened.");
                    return;
                }
                password = entered;
                // Saved only once it has signed in (see Poll), so a typo is never remembered.
                unverified = true;
            }
            disconnectReason = 0;
            loginComplete = false;
            phase = new SessionPhase.Connecting(clock.ElapsedMilliseconds, unverified, reclaimedOrphan);
            try {
                if (rdp == null) {
                    rdp = new RdpBox(); window.AttachViewer(rdp); ocx = rdp.EnsureOcx();
                    // A refused password must come back to Annex as a disconnect. Windows' own "Your credentials did not
                    // work" prompt would block the viewer, and whatever is typed there never reaches Annex.
                    try { ((IMsRdpClientNonScriptable5)ocx).put_AllowPromptingForCredentials(false); }
                    catch (Exception ex) { AppLog.Write("credential prompt setting: " + ex.Message); }
                    try {
                        disconnectEvents = new AxHost.ConnectionPointCookie(ocx, new RdpEventSink(
                            reason => { disconnectReason = reason; loginComplete = false; AppLog.Write("viewer disconnect reason " + reason); },
                            (w, h) => {
                                if (window.IsDisposed || !window.IsHandleCreated || rdp == null) return;
                                rdp.RefreshSmartSizing();
                                window.BeginInvoke(new Action(delegate {
                                    if (!window.IsDisposed && rdp != null) rdp.RefreshSmartSizing();
                                }));
                            },
                            delegate {
                                loginComplete = true;
                                if (window.IsDisposed || !window.IsHandleCreated) return;
                                window.BeginInvoke(new Action(delegate {
                                    if (window.IsDisposed || State() != 1) return;
                                    if (phase.Kind == PhaseKind.Connecting || phase.Kind == PhaseKind.Reconnecting) {
                                        Poll();
                                        return;
                                    }
                                    var live = phase as SessionPhase.Connected;
                                    if (live != null && !live.ViewerShown)
                                        RevealConnectedViewer(live);
                                }));
                            }), typeof(IRdpClientEvents));
                    }
                    catch (Exception ex) { AppLog.Write("disconnect events: " + ex.Message); }
                    scale = new RdpScaleSettings(name => { object value; ((IMsRdpExtendedSettings)ocx).get_Property(name, out value); return value; }, (name, value) => { ((IMsRdpExtendedSettings)ocx).put_Property(name, ref value); });
                }
                ocx.Server = "localhost"; ocx.UserName = account; ocx.AdvancedSettings2.ClearTextPassword = password;
                DisplaySettings display = LoadDisplaySettings();
                window.SetDisplayResolution(display.Width, display.Height);
                ocx.DesktopWidth = display.Width; ocx.DesktopHeight = display.Height;
                try { ocx.AdvancedSettings2.SmartSizing = true; } catch { }
                try { scale.Apply(display.Scale); } catch (Exception ex) { AppLog.Write("scale: " + ex.Message); }
                try { ocx.ColorDepth = 32; } catch { }
                try { ocx.AdvancedSettings9.EnableCredSspSupport = true; }
                catch { try { ocx.AdvancedSettings7.EnableCredSspSupport = true; } catch { } }
                try { ocx.AdvancedSettings9.AuthenticationLevel = 0; } catch { }
                try { ocx.AdvancedSettings9.EnableAutoReconnect = true; } catch { }
                try { ocx.AdvancedSettings9.GrabFocusOnConnect = false; } catch { }
                // Disable unused RDP device redirection channels (keep audio redirection intact for local playback and Sunshine/Apollo capture).
                try { ocx.AdvancedSettings9.RedirectPrinters = false; } catch { }
                try { ocx.AdvancedSettings9.RedirectDrives = false; } catch { }
                try { ocx.AdvancedSettings9.RedirectPorts = false; } catch { }
                try { ocx.AdvancedSettings9.RedirectSmartCards = false; } catch { }
                try { ocx.AdvancedSettings9.RedirectPOSDevices = false; } catch { }
                object valueChild = true; ((IMsRdpExtendedSettings)ocx).put_Property("ConnectToChildSession", ref valueChild);
                // Share the uncompressed framebuffer across the local child session instead of H.264 encode/decode.
                try { object valueFbr = true; ((IMsRdpExtendedSettings)ocx).put_Property("EnableFrameBufferRedirection", ref valueFbr); } catch { }
                try { object valueHw = true; ((IMsRdpExtendedSettings)ocx).put_Property("EnableHardwareMode", ref valueHw); } catch { }
                // EnableZoom allows SmartSizing to scale UP beyond DesktopWidth x DesktopHeight (e.g. 1080p guest on 4K fullscreen)
                // instead of capping at 1:1 with a grey border.
                try { object valueZoom = true; ((IMsRdpExtendedSettings)ocx).put_Property("EnableZoom", ref valueZoom); } catch { }
                // Allow automatic relative mouse capture on Win11 24H2+ when a game hides the cursor,
                // while preserving seamless absolute pointer entry/exit on normal desktop UI.
                try { object valueRelMouse = true; ((IMsRdpExtendedSettings)ocx).put_Property("AllowRelativeMouseMode", ref valueRelMouse); } catch { }
                window.SetSession("Connecting...", "Opening the second Windows desktop. Keep the viewer attached during your stream.", false, true);
                window.ShowGuidance("Connecting...", "Opening your Annex desktop. This takes a few seconds.");
                window.FlushStagePaint();
                long started = clock.ElapsedMilliseconds;
                RdpInputSettings.Connect(ocx, new Action<string>(message => { AppLog.Write(message); window.SetNotice(message); }));
                AppLog.Write("connect call took " + (clock.ElapsedMilliseconds - started) + " ms");
            }
            catch (Exception ex) {
                AppLog.Write("connect failed: " + ex);
                if (phase.Kind != PhaseKind.Exiting) {
                    phase = SessionPhase.Idle;
                    window.SetSession("Connection failed", ex.Message, false, true);
                    window.SetNotice("Check your Windows password, session support, and launcher.log, then try again.");
                }
                if (ocx == null && rdp != null) DisposeRdp();
            }
        }
        void Reconnect()
        {
            if (phase.Kind == PhaseKind.SetupRequired || phase.Kind == PhaseKind.Prompting || phase.IsEnding) return;
            loginComplete = false;
            uint previousChild = ActiveChild;
            requests.Update(0, false); rpc.ClearPending();
            UpdateHostForChild(previousChild, 0);
            try {
                if (State() != 0) {
                    if (phase.Kind == PhaseKind.Connected) CaptureBackdropSnapshot();
                    ocx.Disconnect();
                    phase = new SessionPhase.Reconnecting(true, clock.ElapsedMilliseconds + 350, false);
                    window.SetSession("Reconnecting...", "Reconnecting to your Annex desktop.", false, true);
                    window.ShowGuidance("Reconnecting...", "Checking the Annex desktop.");
                } else {
                    phase = SessionPhase.Idle;
                    Connect();
                }
            } catch (Exception ex) {
                phase = SessionPhase.Idle;
                window.SetNotice("Reconnect failed: " + ex.Message);
            }
        }
        void Poll()
        {
            long now = clock.ElapsedMilliseconds;
            switch (phase.Kind) {
                case PhaseKind.Exiting:
                case PhaseKind.SetupRequired:
                case PhaseKind.Prompting:
                    return;

                case PhaseKind.SigningOut: {
                    var signing = (SessionPhase.SigningOut)phase;
                    // Wait for the viewer to drop the signed-out desktop (force it after 15 s), then offer a fresh start.
                    if (State() != 0 && now - signing.StartedAt > 15000) try { ocx.Disconnect(); } catch (Exception) { }
                    if (State() == 0) ReturnToIdle("The Annex desktop was signed out. Start a new one when you're ready.");
                    return;
                }

                case PhaseKind.Canceling:
                    if (State() == 0) {
                        phase = SessionPhase.Idle;
                        window.SetOrphanedSession(Program.FindUserChildSessions().Length > 0);
                    }
                    return;

                case PhaseKind.Idle:
                    window.SetOrphanedSession(Program.FindUserChildSessions().Length > 0);
                    return;

                case PhaseKind.Reconnecting: {
                    var rec = (SessionPhase.Reconnecting)phase;
                    int st = State();
                    if (st == 1) {
                        var live = new SessionPhase.Connected(now);
                        phase = live;
                        PollConnected(live, now);
                    } else if (st != 0) {
                        window.SetSession("Connecting...", "Windows is opening the second desktop.", false, true);
                    } else {
                        window.SetOrphanedSession(Program.FindUserChildSessions().Length > 0);
                        window.SetSession("Reconnecting...", "The viewer disconnected. Your Annex desktop may still be running.", false, true);
                        if (now >= rec.ReadyAt && modalDepth == 0) Connect();
                    }
                    return;
                }

                case PhaseKind.Connecting: {
                    var connecting = (SessionPhase.Connecting)phase;
                    int st = State();
                    if (st == 1) {
                        string notice;
                        if (connecting.PasswordUnverified) {
                            bool saved = Program.SavePassword(password);
                            notice = saved ? "Signed in. Your password is saved for next time." : "Signed in, but could not save cred.bin (see launcher.log).";
                        } else {
                            notice = "Signed in.";
                        }
                        window.SetNotice(notice + (graphicsNotice != null ? " " + graphicsNotice : ""));
                        var live = new SessionPhase.Connected(now);
                        phase = live;
                        PollConnected(live, now);
                    } else if (st == 0) {
                        if (SignInFailure.IsSignInFailure(disconnectReason)) {
                            SignInRefused(disconnectReason, connecting.PasswordUnverified);
                            return;
                        }
                        if (connecting.SawRdpProgress && HandleDisconnect(false, connecting.ReclaimedOrphan))
                            return;
                        if (connecting.PasswordUnverified && now - connecting.StartedAt > 3000) {
                            SignInRefused(0, true);
                            return;
                        }
                        window.SetOrphanedSession(Program.FindUserChildSessions().Length > 0);
                        if (now - connecting.StartedAt > 6000) {
                            phase = new SessionPhase.Reconnecting(false, now, connecting.ReclaimedOrphan);
                            Connect();
                        }
                    } else {
                        connecting.SawRdpProgress = true;
                        window.SetSession("Connecting...", "Windows is opening the second desktop.", false, true);
                    }
                    return;
                }

                case PhaseKind.Connected: {
                    var live = (SessionPhase.Connected)phase;
                    int st = State();
                    if (st == 1) {
                        PollConnected(live, now);
                    } else if (st == 0) {
                        loginComplete = false;
                        if (live.ViewerShown) {
                            live.ViewerShown = false;
                            window.ShowGuidance("Reconnecting...", "The viewer lost its connection. Your Annex desktop and its apps keep running.");
                        }
                        uint oldChild = live.Child;
                        live.Child = 0;
                        requests.Update(0, false); rpc.ClearPending();
                        if (appWindow != null && !appWindow.IsDisposed) appWindow.SetAvailable(false);
                        UpdateHostForChild(oldChild, 0);
                        if (HandleDisconnect(true, false)) return;
                        phase = new SessionPhase.Reconnecting(false, now + 6000, false);
                        window.SetOrphanedSession(Program.FindUserChildSessions().Length > 0);
                        window.SetSession("Reconnecting...", "The viewer disconnected. Your Annex desktop may still be running.", false, true);
                    } else {
                        loginComplete = false;
                        if (live.ViewerShown) {
                            live.ViewerShown = false;
                            window.ShowGuidance("Reconnecting...", "The viewer lost its connection. Your Annex desktop and its apps keep running.");
                        }
                        window.SetSession("Connecting...", "Windows is opening the second desktop.", false, true);
                    }
                    return;
                }
            }
        }

        bool IsViewerReadyToReveal(SessionPhase.Connected live, long now)
        {
            return loginComplete || (rdp != null && rdp.HasOutputSurface()) || now - live.ConnectedAt >= 1200;
        }

        void RevealConnectedViewer(SessionPhase.Connected live)
        {
            if (live.ViewerShown) return;
            live.ViewerShown = true;
            window.RevealViewer();
            RdpInputSettings.Apply(ocx, window.InputMode == ViewerInputMode.Takeover);
        }

        void PollConnected(SessionPhase.Connected live, long now)
        {
            // Keep the dark booting stage up until RDP logon / output surface is ready (never flashing blank/white).
            if (!live.ViewerShown && IsViewerReadyToReveal(live, now))
                RevealConnectedViewer(live);
            if (live.LastBackdropAt == 0 || now - live.LastBackdropAt > 45000)
                CaptureBackdropSnapshot();
            window.SetOrphanedSession(false);
            uint actual = 0, found;
            if (Win32.WTSGetChildSessionId(out found) && PeerIdentity.IsTarget(found, (uint)NativeProcess.CurrentSession(), Win32.WTSGetActiveConsoleSessionId()))
                actual = found;
            UpdateHostForChild(live.Child, actual);
            if (actual != 0 && actual != live.Child) {
                live.ChildSince = now;
                live.SyncedNoneChild = 0;
                SessionEnvironment.TryPrepareChildSession((int)actual);
            }
            requests.Update(actual, actual != 0);
            live.Child = actual;
            if (appWindow != null && !appWindow.IsDisposed) appWindow.SetAvailable(actual != 0);
            window.SetSession("Connected", "The Annex desktop is attached. You can keep using your physical desktop.", true, true);
            bool shouldPollHost = selection != HostSelection.NoneId || live.SyncedNoneChild != actual;
            if (actual != 0 && !rpc.IsBusy && modalDepth == 0 && shouldPollHost)
                DispatchAgent(AgentOperation.Host(new AgentRequest { Command = "STATUS" }, true));
        }

        void UpdateHostForChild(uint oldChild, uint newChild)
        {
            HostSnapshot pending = LauncherPolicy.ForSession(host, oldChild, newChild, selection == HostSelection.NoneId);
            if (!Object.ReferenceEquals(host, pending)) { host = pending; window.SetHost(host); }
        }

        // Serialized agent RPC dispatcher: preserves each caller's operation kind across queued work.
        async void DispatchAgent(AgentOperation op)
        {
            uint target = ActiveChild;
            if (phase.IsEnding || !StillConnected(target)) return;
            AppWindow picker = op.Kind == AgentOpKind.AppPicker ? appWindow : null;
            if (op.Kind == AgentOpKind.AppPicker && (picker == null || picker.IsDisposed)) return;
            if (!rpc.TryBegin(op)) return;
            int token = requests.Generation;
            if (!op.Quiet) window.SetBusy(true);
            AgentOperation next = null;
            try {
                AgentReply reply = await Task.Run(() => client.Request(target, op.Request));
                if (!window.IsDisposed && requests.Accepts(token, target) && StillConnected(target)) {
                    switch (op.Kind) {
                        case AgentOpKind.Host:
                            ApplyHostReply(op.Request, reply, target);
                            break;
                        case AgentOpKind.QuickAppsRefresh:
                            knownApps = reply.Apps ?? Array.Empty<AgentApp>();
                            window.SetQuickApps(knownApps, reply.AppDiagnostic);
                            break;
                        case AgentOpKind.QuickAppLaunch:
                            if (reply.Apps != null && reply.Apps.Length > 0) {
                                knownApps = reply.Apps;
                                window.SetQuickApps(knownApps, "");
                            }
                            if (!string.IsNullOrEmpty(reply.AppDiagnostic)) window.SetNotice(reply.AppDiagnostic);
                            else AppLog.Write("App launch: " + reply.Status.Message);
                            break;
                        case AgentOpKind.AppPicker:
                            if (reply.Apps != null && reply.Apps.Length > 0) {
                                knownApps = reply.Apps;
                                window.SetQuickApps(knownApps, "");
                            }
                            if (picker != null && !picker.IsDisposed) {
                                string detail = reply.AppDiagnostic;
                                if (op.Request.Command == "LAUNCH_APP" && string.IsNullOrEmpty(detail)) detail = reply.Status.Message;
                                picker.SetApps(reply.Apps, detail);
                            }
                            break;
                    }
                }
            }
            catch (Exception ex) {
                if (!window.IsDisposed && !phase.IsEnding) {
                    switch (op.Kind) {
                        case AgentOpKind.Host:
                            if (!AgentStarting) window.SetNotice("Host check failed: " + ex.Message);
                            break;
                        case AgentOpKind.QuickAppsRefresh:
                            if (knownApps.Length == 0) window.SetQuickApps(Array.Empty<AgentApp>(), ex.Message);
                            break;
                        case AgentOpKind.QuickAppLaunch:
                            window.SetNotice("Could not launch app: " + ex.Message);
                            break;
                        case AgentOpKind.AppPicker:
                            if (picker != null && !picker.IsDisposed) picker.SetApps(Array.Empty<AgentApp>(), ex.Message);
                            break;
                    }
                }
            }
            finally {
                if (!op.Quiet && !window.IsDisposed) window.SetBusy(false);
                next = rpc.Finish();
            }
            if (phase.IsEnding || window.IsDisposed) return;
            if (next != null) { DispatchAgent(next); return; }
            if (rpc.TakeAutoStart()) StartHost();
        }

        void ApplyHostReply(AgentRequest request, AgentReply result, uint requestedChild)
        {
            bool agentDown = result.Status.State == HostState.Unavailable || result.Status.State == HostState.Checking;
            if (agentDown && (result.Hosts == null || result.Hosts.Length == 0) && knownHosts.Length > 0)
                result.Hosts = knownHosts;
            if (agentDown && string.IsNullOrEmpty(result.SelectionId) && !string.IsNullOrEmpty(selection))
                result.SelectionId = selection;
            selection = result.SelectionId; requests.Select(selection);
            knownHosts = result.Hosts ?? Array.Empty<AgentHost>();
            var live = phase as SessionPhase.Connected;
            if (live != null && selection == HostSelection.NoneId && result.Status.State != HostState.Unavailable)
                live.SyncedNoneChild = requestedChild;
            // The helper starts with the new desktop sign-in; give it a minute before calling it unavailable.
            if (result.Status.State == HostState.Unavailable && AgentStarting && result.Status.Message != AgentClient.OutdatedAgent) {
                result.Status = new HostSnapshot(HostState.Checking, "Starting the Annex helper in the new desktop...", 0);
                result.Diagnostic = "";
            }
            host = result.Status; window.SetDiscovery(result);
            if (request.Command == "STATUS" || request.Command == "SELECT_HOST") {
                if (autoStart.ShouldStart(requestedChild, selection, host.State, true) && LauncherPolicy.CanStartHost(host, true))
                    rpc.DeferAutoStart();
            }
        }

        void StartHost()
        {
            uint target = ActiveChild;
            string targetSelection = selection;
            if (string.IsNullOrEmpty(targetSelection) || targetSelection == HostSelection.NoneId || !StillConnected(target) || !LauncherPolicy.CanStartHost(host, true)) return;
            autoStart.Suppress(target, targetSelection);
            DispatchAgent(AgentOperation.Host(new AgentRequest { Command = "START_HOST", SelectionId = targetSelection }, false));
        }
        async void DiscoverBeforeConnect() {
            try {
                var found = await Task.Run(() => HostDiscovery.Find(root, new NativeHostDiscovery()));
                if (window.IsDisposed || (phase.Kind != PhaseKind.Idle && phase.Kind != PhaseKind.SetupRequired) || State() != 0) return;
                var localHosts = new System.Collections.Generic.List<AgentHost>();
                preconnectHostIds.Clear();
                foreach (HostInstallation inst in found.Installations) {
                    if (!HostSelection.Usable(inst)) continue;
                    string preId = HostProfiles.Digest("preconnect|" + inst.Id);
                    preconnectHostIds[preId] = inst.Id;
                    localHosts.Add(new AgentHost {
                        Id = preId,
                        Name = inst.DisplayName,
                        Path = HostInstallation.Limit(inst.ExecutablePath, 1024),
                        Version = inst.Version
                    });
                }
                knownHosts = localHosts.ToArray();
                string saved = HostSelectionStore.Load(Path.Combine(root, "host-selection.txt"));
                string diag = HostInstallation.Limit(string.Join(" ", found.Diagnostics), 512);
                if (saved == HostSelection.NoneId) {
                    selection = HostSelection.NoneId;
                    host = LauncherPolicy.LocalOnlySnapshot();
                    window.SetDiscovery(new AgentReply { SelectionId = HostSelection.NoneId, Hosts = knownHosts, Status = host, Diagnostic = diag });
                } else {
                    var choice = HostSelection.Choose(found.Installations, saved, null);
                    string preSel = choice.Selected != null ? HostProfiles.Digest("preconnect|" + choice.Selected.Id) : (knownHosts.Length == 0 ? HostSelection.NoneId : "");
                    window.SetDiscovery(new AgentReply { SelectionId = preSel, Hosts = knownHosts, Status = LauncherPolicy.DiscoverySnapshot(found, false), Diagnostic = diag });
                }
                string registered = InstallationIdentity.Load(); if (registered != null && !InstallationIdentity.SameRoot(registered, root)) window.SetNotice("The helper is registered for " + registered + ". Open that folder's EXE, or use Setup / repair to register this folder.");
            } catch (Exception ex) { if (!window.IsDisposed) window.SetNotice("Host discovery did not finish: " + ex.Message); }
        }
        // Downloads portable Sunshine via scripts\install-sunshine.ps1 in a visible window (the EXE itself
        // never downloads or runs downloaded programs), then refreshes the host card.
        async void InstallSunshine() {
            if (installing || phase.IsEnding) return;
            bool confirmed;
            using (EnterModal())
                confirmed = AnnexDialog.Ask(window, "Install Sunshine?", "Annex downloads the latest portable Sunshine from LizardByte on GitHub, checks it, and puts it in this Annex folder. It does not touch your main host. Windows asks once for administrator approval.", "Install", "Cancel", false);
            if (!confirmed || phase.IsEnding || window.IsDisposed) return;
            installing = true;
            var progress = new InstallWindow("Installing Sunshine");
            try {
                var start = new ProcessStartInfo("powershell.exe", "-NoProfile -ExecutionPolicy Bypass -File \"" + Path.Combine(root, "scripts", "install-sunshine.ps1") + "\" -Report") {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = root
                };
                using (var process = new Process { StartInfo = start, EnableRaisingEvents = true }) {
                    bool canceled = false;
                    bool started = false;
                    progress.CancelRequested += delegate {
                        canceled = true;
                        if (!started) return;
                        try { if (!process.HasExited) process.Kill(); } catch { }
                    };
                    process.OutputDataReceived += (s, e) => {
                        string line = e.Data;
                        if (line == null) return;
                        try {
                            if (!progress.IsDisposed && progress.IsHandleCreated)
                                progress.BeginInvoke(new Action(() => {
                                    if (!progress.IsDisposed) progress.Report(line);
                                }));
                        }
                        catch (ObjectDisposedException) { }
                        catch (InvalidOperationException) { }
                    };
                    process.ErrorDataReceived += (s, e) => { if (!string.IsNullOrEmpty(e.Data)) AppLog.Write("install-sunshine: " + e.Data); };
                    Task<int> finished = null;
                    progress.Shown += delegate {
                        if (canceled) { progress.Finish(false, "Installation canceled."); return; }
                        try { process.Start(); started = true; process.BeginOutputReadLine(); process.BeginErrorReadLine(); }
                        catch (Exception ex) { progress.Finish(false, "Could not start PowerShell: " + ex.Message); return; }
                        finished = Task.Run(() => { process.WaitForExit(); return process.ExitCode; });
                        _ = finished.ContinueWith(t => {
                            bool faulted = t.IsFaulted;
                            bool taskCanceled = t.IsCanceled;
                            int exitCode = (!faulted && !taskCanceled) ? t.Result : -1;
                            if (faulted && t.Exception != null)
                                AppLog.Write("install-sunshine wait failed: " + t.Exception.GetBaseException().Message);
                            try {
                                if (!progress.IsDisposed && progress.IsHandleCreated)
                                    progress.BeginInvoke(new Action(() => {
                                        if (progress.IsDisposed || progress.Finished) return;
                                        if (canceled || taskCanceled)
                                            progress.Finish(false, "Installation canceled.");
                                        else if (faulted)
                                            progress.Finish(false, "The installer stopped unexpectedly; see launcher.log.");
                                        else
                                            progress.Finish(exitCode == 0, exitCode == 0 ? "Sunshine is ready." : "The installer stopped unexpectedly; see launcher.log.");
                                    }));
                            }
                            catch (ObjectDisposedException) { }
                            catch (InvalidOperationException) { }
                        });
                    };
                    using (EnterModal()) progress.ShowDialog(window);
                    if (finished != null) {
                        try { await finished; }
                        catch (Exception ex) { AppLog.Write("install-sunshine exit wait: " + ex.Message); }
                    }
                }
                if (window.IsDisposed || phase.IsEnding) return;
                window.SetNotice("Checking the host...");
                if (StillConnected(ActiveChild)) DispatchAgent(AgentOperation.Host(new AgentRequest { Command = "STATUS" }, false));
                else DiscoverBeforeConnect();
            }
            catch (Exception ex) { if (!window.IsDisposed) window.SetNotice("Could not start the Sunshine installer: " + ex.Message); }
            finally { installing = false; progress.Dispose(); }
        }
        async void SetupRepair() {
            if (settingUp || phase.IsEnding) return; settingUp = true;
            try {
                using (var process = Process.Start(new ProcessStartInfo(Application.ExecutablePath, "-setup") { UseShellExecute = true, WorkingDirectory = root, WindowStyle = ProcessWindowStyle.Hidden })) {
                    if (process == null) throw new IOException("Windows did not start setup."); await Task.Run(() => process.WaitForExit());
                    if (phase.IsEnding || window.IsDisposed) return;
                    bool enabled; bool ready = process.ExitCode == 0 && Win32.ChildSessionsEnabled(out enabled) && enabled; if (HardwareGraphics.Enabled()) graphicsNotice = null;
                    if (ready && phase.Kind == PhaseKind.SetupRequired) phase = SessionPhase.Idle;
                    if (ready && State() == 0) { window.SetSession("Ready", "Windows desktop setup is ready. A streaming host is optional.", false, true); window.ShowGuidance("Ready for a second desktop", "Choose Start desktop. If a helper is already running from an older EXE, restart it inside the Annex desktop after saving your work."); }
                    window.SetNotice(ready ? "Setup is ready. Existing Annex desktops may need their helper restarted; your apps were left open." : "Setup did not finish. Review the setup message and launcher.log, then retry.");
                }
            } catch (Exception ex) { if (!window.IsDisposed) window.SetNotice("Setup failed: " + ex.Message); }
            finally { settingUp = false; }
        }
        void BrowseHost() {
            uint target = ActiveChild;
            if (rpc.IsBusy || !StillConnected(target)) return;
            using (var picker = new OpenFileDialog { Title = "Choose Sunshine, Apollo or VibePollo", Filter = "Streaming host executable (*.exe)|*.exe", CheckFileExists = true }) {
                var approval = new SessionConfirmation(requests, target);
                DialogResult result;
                using (EnterModal()) result = picker.ShowDialog(window);
                if (result != DialogResult.OK || !approval.CanProceed(ActiveChild) || !StillConnected(ActiveChild)) return;
                try { var chosen = HostDiscovery.FromExecutable(picker.FileName, new NativeHostDiscovery()); HostSelectionStore.Save(Path.Combine(root, "host-selection.txt"), chosen.Id); requests.Select("browsed:" + chosen.Id); selection = ""; DispatchAgent(AgentOperation.Host(new AgentRequest { Command = "STATUS" }, false)); }
                catch (Exception ex) { window.SetNotice(ex.Message); }
            }
        }
        void OpenApps() {
            if (!StillConnected(ActiveChild)) return;
            if (appWindow != null && !appWindow.IsDisposed) { appWindow.Activate(); return; }
            appWindow = new AppWindow();
            appWindow.FormClosed += delegate { appWindow = null; };
            appWindow.RefreshRequested += delegate { DispatchAgent(AgentOperation.AppPicker(new AgentRequest { Command = "LIST_APPS" })); };
            appWindow.LaunchRequested += id => DispatchAgent(AgentOperation.AppPicker(new AgentRequest { Command = "LAUNCH_APP", AppId = id }));
            appWindow.BrowseRequested += delegate {
                var approval = new SessionConfirmation(requests, ActiveChild);
                using (var picker = new OpenFileDialog { Title = "Choose an installed app or game", Filter = "Windows application (*.exe)|*.exe", CheckFileExists = true }) {
                    DialogResult result;
                    using (EnterModal()) result = picker.ShowDialog(appWindow);
                    if (result == DialogResult.OK && approval.CanProceed(ActiveChild) && StillConnected(ActiveChild))
                        DispatchAgent(AgentOperation.AppPicker(new AgentRequest { Command = "REGISTER_APP", ExecutablePath = picker.FileName }));
                }
            };
            appWindow.Show(window);
            DispatchAgent(AgentOperation.AppPicker(new AgentRequest { Command = "LIST_APPS" }));
        }
        void RefreshQuickApps()
        {
            if (phase.IsEnding || !StillConnected(ActiveChild)) return;
            if (knownApps.Length > 0) window.SetQuickApps(knownApps, "");
            else window.SetQuickApps(Array.Empty<AgentApp>(), "Loading apps...");
            DispatchAgent(AgentOperation.QuickAppsRefresh());
        }
        void LaunchQuickApp(string appId)
        {
            if (phase.IsEnding || string.IsNullOrEmpty(appId) || !StillConnected(ActiveChild)) return;
            DispatchAgent(AgentOperation.QuickAppLaunch(appId));
        }

        // The Annex desktop was signed out (End session, or Sign out inside it): return to Idle instead of
        // reconnecting, which would start a fresh desktop. On Windows 11 builds where a wedged
        // DisconnectedLoggedOn child session rejects attachment (0x80004005 / 0x800708CA -> reason 12/18),
        // automatically reclaim the wedged session once and retry connecting.
        bool HandleDisconnect(bool wasConnected, bool reclaimedOrphan)
        {
            int reason = -1;
            try { reason = (int)ocx.ExtendedDisconnectReason; } catch (Exception) { }
            AppLog.Write("viewer disconnected, extended reason " + reason);
            if (!wasConnected && !reclaimedOrphan && (reason == 12 || reason == 18 || reason == 5) && Program.FindUserChildSessions().Length > 0) {
                AppLog.Write("reclaiming wedged child session after extended reason " + reason);
                window.SetNotice("Reclaiming a wedged background session and opening a clean Annex desktop...");
                Program.LogoffAllUserChildSessions(true);
                window.SetOrphanedSession(false);
                phase = new SessionPhase.Reconnecting(false, clock.ElapsedMilliseconds, true);
                return true;
            }
            if (reason != 2 && reason != 12) return false;
            ReturnToIdle("The Annex desktop was signed out. Start a new one when you're ready.");
            return true;
        }

        // Windows refused the sign-in (reason from the viewer, 0 if unknown). Never retry it on a timer: a stale
        // saved password would be sent every few seconds and can lock the account.
        void SignInRefused(int reason, bool passwordWasUnverified)
        {
            bool cleared = false;
            if (passwordWasUnverified) password = null; // typed just now and never saved
            else if (SignInFailure.ForgetPassword(reason)) { password = null; cleared = Program.ClearPassword(); }
            AppLog.Write("sign-in refused (reason " + reason + ")" + (passwordWasUnverified ? "; the new password was not saved" : cleared ? "; saved password removed" : ""));
            disconnectReason = 0;
            phase = SessionPhase.Idle;
            bool locked = reason == SignInFailure.AccountLockedOut;
            window.SetSession("Sign-in failed", locked ? "Windows locked this account for now." : "Windows didn't accept the sign-in. Choose Start desktop to try again.", false, true);
            window.ShowGuidance(locked ? "Account locked for now" : "That password didn't work", SignInAccount.Current().FailureHelp(Environment.MachineName + "\\" + Environment.UserName, reason));
            window.SetNotice(cleared ? "Sign-in failed. The saved password was removed; Annex asks for it next time." : "Sign-in failed. Nothing was saved.");
        }

        void ResetToDisconnectedUi(string notice)
        {
            disconnectReason = 0;
            loginComplete = false;
            requests.Update(0, false); rpc.ClearPending();
            host = selection == HostSelection.NoneId
                ? LauncherPolicy.LocalOnlySnapshot()
                : new HostSnapshot(HostState.Waiting, "Start the Annex desktop to check its host.", 0);
            window.SetHost(host);
            window.SetEnding(false);
            window.SetSession("Not connected", "Start a separate desktop for your stream. Keep this viewer attached while playing.", false, true);
            window.ShowGuidance("Annex desktop", "");
            if (appWindow != null && !appWindow.IsDisposed) appWindow.Close();
            window.SetNotice(notice);
        }

        // Back to the "Start desktop" state after a sign-out; Annex stays open.
        void ReturnToIdle(string notice)
        {
            phase = SessionPhase.Idle;
            try { if (State() != 0) ocx.Disconnect(); } catch (Exception) { }
            ResetToDisconnectedUi(notice);
        }

        void EndSession()
        {
            if (phase.IsEnding || phase.Kind == PhaseKind.Prompting || modalDepth > 0) return;
            uint liveChild = StillConnected(ActiveChild) ? ActiveChild : 0;
            UserChildSession[] orphans = liveChild != 0 ? Array.Empty<UserChildSession>() : Program.FindUserChildSessions();
            if (liveChild == 0 && orphans.Length == 0) return;
            var approval = liveChild != 0 ? new SessionConfirmation(requests, liveChild) : null;
            if (liveChild != 0 && !approval.CanProceed(liveChild)) return;
            if (window.ParkedInTray) window.RestoreFromTray();
            bool answer;
            using (EnterModal())
                answer = AnnexDialog.Ask(window, "End the Annex session?", "This signs out the Annex desktop. Games and apps running in it will close. Annex stays open so you can start a new one.", "Sign out", "Cancel", true);
            if (!answer || phase.IsEnding) return;
            if (liveChild != 0 && (!approval.CanProceed(ActiveChild) || !StillConnected(approval.Child))) {
                window.SetNotice("The desktop connection changed. Review it and choose End session again."); return;
            }
            if (liveChild == 0) {
                Program.LogoffAllUserChildSessions(true);
                window.SetOrphanedSession(false);
                ReturnToIdle("The Annex desktop was signed out. Start a new one when you're ready.");
                return;
            }
            SessionPhase previousPhase = phase;
            CaptureBackdropSnapshot();
            phase = new SessionPhase.SigningOut(clock.ElapsedMilliseconds);
            requests.Update(0, false); rpc.ClearPending(); window.SetEnding(true);
            // Cover the viewer first: it paints white while the desktop signs out.
            window.ShowGuidance("Signing out...", "Closing the Annex desktop and the apps running in it."); window.FlushStagePaint();
            try {
                new ChildSessionController(Program.GetChildSessionId, Program.LogoffChildSession).EndConfirmedSession(approval.Child, (uint)NativeProcess.CurrentSession(), Win32.WTSGetActiveConsoleSessionId());
                window.SetNotice("Signing out the Annex desktop...");
            }
            catch (Exception ex) {
                phase = previousPhase;
                window.SetEnding(false);
                var restored = phase as SessionPhase.Connected;
                if (restored != null) { restored.ViewerShown = true; window.RevealViewer(); }
                AppLog.Write("signout failed: " + ex.Message);
                using (EnterModal()) AnnexDialog.Tell(window, "Could not sign out", ex.Message, true);
            }
        }

        public void Dispose()
        {
            DisposeRdp();
            requests.Close();
            timer.Dispose();
            watch.Dispose();
            tray.Dispose();
            menu.Dispose();
            window.Dispose();
            if (ownedTrayIcon != null) ownedTrayIcon.Dispose();
            if (ownedIcon != null) {
                if (object.ReferenceEquals(Theme.AppIcon, ownedIcon)) Theme.AppIcon = null;
                ownedIcon.Dispose();
            }
        }
    }
}
