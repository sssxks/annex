using System;
using System.Collections.Generic;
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
        readonly DisplayConfigMonitor displayConfig;
        readonly LauncherWindow window;
        readonly ViewerCursor viewerCursor;
        readonly AgentClient client;
        readonly SessionRequestGate requests = new SessionRequestGate();
        readonly HostAutoStartPolicy autoStart = new HostAutoStartPolicy();
        readonly AgentRpcQueue rpc = new AgentRpcQueue();
        readonly Dictionary<string, string> preconnectHostIds = new Dictionary<string, string>(StringComparer.Ordinal);
        readonly Stopwatch clock = Stopwatch.StartNew();
        readonly Timer timer = new Timer { Interval = 2000 };
        // Cheap 250 ms check of the viewer state only, so a dropped desktop is covered before the RDP control paints white.
        readonly Timer watch = new Timer { Interval = 250 };
        readonly NotifyIcon tray;
        readonly ContextMenuStrip menu = new ContextMenuStrip();
        readonly ToolStripMenuItem showItem, minimizeItem, troubleshootItem, forgetPasswordItem, detachItem, exitItem;
        readonly Icon ownedIcon, ownedTrayIcon;
        readonly System.Threading.EventWaitHandle detachSignal;
        RdpBox rdp;
        dynamic ocx;
        RdpScaleSettings scale;
        AxHost.ConnectionPointCookie disconnectEvents;
        SessionPhase phase;
        int disconnectReason, modalDepth;
        string password, selection = "";
        AgentHost[] knownHosts = Array.Empty<AgentHost>();
        AgentApp[] knownApps = Array.Empty<AgentApp>();
        AppWindow appWindow;
        bool explicitExit, detachExit, installing, loginComplete, revealOnConnect, trayBalloonShown;
        HostSnapshot host = new HostSnapshot(HostState.Waiting, "Start the Annex desktop to check its Sunshine instance.", 0);

        uint ActiveChild => phase is SessionPhase.Connected live ? live.Child : 0;
        bool AgentStarting => phase is SessionPhase.Connected live && clock.ElapsedMilliseconds - live.ChildSince < 60000;
        static bool HasOrphanChild() => Program.FindUserChildSessions().Length > 0;
        T RunModal<T>(Func<T> body) { modalDepth++; try { return body(); } finally { modalDepth--; } }
        void RunModal(Action body) { modalDepth++; try { body(); } finally { modalDepth--; } }

        public LauncherApplication(string baseDirectory)
        {
            root = baseDirectory; client = new AgentClient(root); window = new LauncherWindow();
            detachSignal = new System.Threading.EventWaitHandle(false, System.Threading.EventResetMode.AutoReset, Program.DetachEventName(root));
            detachSignal.Reset();
            viewerCursor = new ViewerCursor(window, root, FocusedChild, () => rdp.RectangleToScreen(rdp.ClientRectangle));
            ownedIcon = Program.LoadAppIcon();
            ownedTrayIcon = Program.LoadSmallIcon(ownedIcon);
            Icon icon = ownedIcon ?? SystemIcons.Application;
            window.Icon = Theme.AppIcon = icon;
            tray = new NotifyIcon { Icon = ownedTrayIcon ?? icon, Visible = true, Text = "Annex" };
            float menuScale = Theme.Scale(window);
            menu.Renderer = Theme.MenuRenderer();
            menu.Font = Theme.DialogBody(menuScale);
            int margin = Theme.Px(24, menuScale);
            menu.ImageScalingSize = new Size(margin, margin);
            ToolStripMenuItem Item(string label, HudGlyph glyph, EventHandler click) =>
                new ToolStripMenuItem(label, null, click) { Tag = glyph, Padding = new Padding(0, Theme.Px(6, menuScale), 0, Theme.Px(6, menuScale)) };
            showItem = Item("Show Annex", HudGlyph.AppWindow, delegate { Show(); });
            minimizeItem = Item("Minimize to tray", HudGlyph.Minus, delegate { MinimizeToTray(); });
            troubleshootItem = Item("Troubleshoot…", HudGlyph.Wrench, delegate { Troubleshoot(); });
            var autoConnectItem = Item("Connect on launch", HudGlyph.Check, (sender, e) => {
                try {
                    ConfigStore.SetAutoConnect(root, !((ToolStripMenuItem)sender).Checked);
                    displayConfig.Reload();
                } catch (Exception ex) {
                    AppLog.Write("save auto-connect: " + ex.Message);
                    tray.ShowBalloonTip(3000, "Could not save Connect on launch", ex.Message, ToolTipIcon.Error);
                }
            });
            forgetPasswordItem = Item("Forget saved password", HudGlyph.LockOpen, delegate {
                bool cleared = Program.ClearPassword();
                password = null;
                try { if (ocx != null) ocx.AdvancedSettings2.ClearTextPassword = ""; } catch { }
                tray.ShowBalloonTip(2000, "Annex", cleared ? "Saved password removed. It will be requested next time you launch." : "Could not clear the saved password in annex.state. Check its file permissions and launcher.log.", cleared ? ToolTipIcon.Info : ToolTipIcon.Error);
            });
            // Let the menu close before disposing the viewer.
            void ExitLauncher(bool detach)
            {
                if (window.IsDisposed) return;
                window.BeginInvoke(new Action(() => {
                    detachExit = detach;
                    explicitExit = !detach;
                    window.Close();
                }));
            }
            detachItem = Item("Detach (keep session)", HudGlyph.ExternalLink, delegate { ExitLauncher(true); });
            exitItem = Item("Exit Annex (ends session)", HudGlyph.Power, delegate { ExitLauncher(false); });
            menu.Items.AddRange(new ToolStripItem[] {
                showItem, minimizeItem, new ToolStripSeparator(),
                autoConnectItem, troubleshootItem, forgetPasswordItem, new ToolStripSeparator(),
                detachItem, exitItem
            });
            menu.Opening += (s, e) => {
                if (window.IsDisposed || phase == null) { e.Cancel = true; return; }
                bool hidden = window.ParkedInTray || !window.Visible || window.WindowState == FormWindowState.Minimized;
                showItem.Visible = hidden;
                minimizeItem.Visible = !hidden;
                autoConnectItem.Checked = displayConfig.LastError == null && displayConfig.Current.AutoConnect;
                autoConnectItem.Enabled = displayConfig.LastError == null;
                troubleshootItem.Enabled = modalDepth == 0 && phase.Kind != PhaseKind.Prompting && !phase.IsEnding;
                exitItem.Enabled = troubleshootItem.Enabled;
                bool hasSession = State() != 0 || ActiveChild != 0 || HasOrphanChild();
                detachItem.Visible = hasSession;
                detachItem.Enabled = exitItem.Enabled;
                exitItem.Text = hasSession ? "Exit Annex (ends session)" : "Exit Annex";
                exitItem.Tag = hasSession ? HudGlyph.Power : HudGlyph.Close;
                forgetPasswordItem.Enabled = Program.HasSavedPassword() || password != null;
            };
            tray.ContextMenuStrip = menu; tray.DoubleClick += delegate { Show(); };

            window.ConnectRequested += delegate { Connect(); };
            window.CancelConnectRequested += delegate { CancelConnect(); };
            window.InputModeChanged += allow => { if (ocx != null && State() == 1) RdpInputSettings.Apply(ocx, allow); };
            window.StartHostRequested += delegate { StartHost(); };
            window.StopHostRequested += delegate {
                uint target = ActiveChild;
                if (!string.IsNullOrEmpty(selection) && selection != HostSelection.NoneId && StillConnected(target)) {
                    autoStart.Suppress(target, selection);
                    DispatchAgent(AgentOperation.Host(new AgentRequest { Command = "STOP_HOST", SelectionId = selection }, false));
                }
            };
            window.SettingsRequested += delegate { string url = LauncherPolicy.SettingsUrl(host); if (url != null && StillConnected(ActiveChild)) TryOpen(url); };
            window.TroubleshootRequested += delegate { Troubleshoot(); };
            window.RefreshHostsRequested += delegate {
                if (phase is SessionPhase.Connected live) live.SyncedNoneChild = 0;
                DispatchAgent(AgentOperation.Host(new AgentRequest { Command = "STATUS" }, false));
            };
            window.HostSelected += id => {
                requests.Select(id);
                selection = id;
                if (id == HostSelection.NoneId) {
                    try { StateStore.SetHostSelection(root, HostSelection.NoneId); } catch (Exception ex) { AppLog.Write("save none selection: " + ex.Message); }
                    host = LauncherPolicy.LocalOnlySnapshot();
                    window.SetDiscovery(new AgentReply { SelectionId = HostSelection.NoneId, Status = host, Hosts = knownHosts });
                } else if (!StillConnected(ActiveChild)) {
                    if (preconnectHostIds.TryGetValue(id, out string installId)) {
                        try { StateStore.SetHostSelection(root, installId); } catch (Exception ex) { AppLog.Write("save host selection: " + ex.Message); }
                    }
                    host = new HostSnapshot(HostState.Waiting, "Start the Annex desktop to run this streaming host.", 0);
                    window.SetDiscovery(new AgentReply { SelectionId = id, Status = host, Hosts = knownHosts });
                }
                if (StillConnected(ActiveChild))
                    DispatchAgent(AgentOperation.Host(new AgentRequest { Command = "SELECT_HOST", SelectionId = id }, false));
            };
            window.ResolutionSelected += ApplyDisplayPreset;
            window.CustomResolutionRequested += delegate { PromptCustomResolution(); };
            window.EditResolutionsRequested += delegate { EditResolutionPresets(); };
            window.BrowseHostRequested += delegate { BrowseHost(); };
            window.OpenAppRequested += delegate { OpenApps(); };
            window.QuickAppsRequested += delegate { RefreshQuickApps(); };
            window.QuickAppLaunchRequested += LaunchQuickApp;
            window.InstallRequested += name => {
                if (name == "Sunshine" && File.Exists(Path.Combine(root, "scripts", "install-sunshine.ps1"))) { InstallSunshine(); return; }
                string url = name == "Sunshine" ? "https://github.com/LizardByte/Sunshine/releases" : name == "Apollo" ? "https://github.com/ClassicOldSong/Apollo/releases" : null;
                if (url != null) TryOpen(url);
            };
            window.EndSessionRequested += delegate { EndSession(); };
            window.MinimizeRequested += delegate { MinimizeToTray(); };
            window.Resize += delegate { if (window.WindowState == FormWindowState.Minimized) { window.WindowState = FormWindowState.Normal; MinimizeToTray(); } };
            long exitDeadline = 0;
            bool WaitingForDisconnect() => clock.ElapsedMilliseconds < exitDeadline && State() != 0;
            window.FormClosing += (s, e) => {
                if (phase.Kind == PhaseKind.Exiting) {
                    if (e.CloseReason == CloseReason.UserClosing && WaitingForDisconnect()) {
                        e.Cancel = true;
                        return;
                    }
                    watch.Stop();
                    DisposeRdp();
                    return;
                }
                if (!phase.IsEnding && e.CloseReason == CloseReason.UserClosing && !explicitExit && !detachExit && (State() != 0 || ActiveChild != 0 || HasOrphanChild())) {
                    if (window.ParkedInTray) window.RestoreFromTray();
                    if (!RunModal(() => AnnexDialog.Ask(window, "Close Annex and end desktop?", "This signs out the Annex desktop and closes its apps. Unsaved changes will be lost. To keep the session, choose Detach from the tray menu.", "End desktop & exit", "Cancel", true))) {
                        e.Cancel = true;
                        return;
                    }
                }
                bool logoffPending = phase is SessionPhase.SigningOut;
                phase = SessionPhase.Exiting;
                requests.Close(); rpc.ClearPending(); timer.Stop(); watch.Stop(); tray.Visible = false;
                // Keep the last periodic backdrop. PrintWindow synchronizes with the compositor
                // and can stall the desktop just as the viewer is being hidden.
                try { window.HideHudForExit(); window.Hide(); } catch { }
                if (detachExit) AppLog.Write("detaching viewer without signing out child session");
                else if (!logoffPending) {
                    try { logoffPending = Program.LogoffAllUserChildSessions(false) > 0; }
                    catch (Exception ex) { AppLog.Write("exit cleanup: " + ex.Message); }
                }
                // Keep the ActiveX client pumping messages until Windows disconnects it.
                // Disposing a live client during logoff can stall other GPU applications.
                if (logoffPending && e.CloseReason == CloseReason.UserClosing && State() != 0) {
                    exitDeadline = clock.ElapsedMilliseconds + 15000;
                    e.Cancel = true;
                    watch.Start();
                    return;
                }
                if (!logoffPending) try { if (State() != 0) ocx.Disconnect(); } catch { }
                DisposeRdp();
            };
            window.Shown += delegate {
                DiscoverBeforeConnect();
                if (displayConfig.LastError == null && displayConfig.Current.AutoConnect
                    && phase.Kind == PhaseKind.Idle && State() == 0 && Program.LoadPassword() != null)
                    window.BeginInvoke(new Action(Connect));
            };
            watch.Tick += delegate {
                if (phase.Kind == PhaseKind.Exiting) {
                    if (!WaitingForDisconnect()) window.Close();
                    return;
                }
                if (!phase.IsEnding && modalDepth == 0 && detachSignal.WaitOne(0)) {
                    detachExit = true;
                    if (!window.IsDisposed) window.Close();
                    return;
                }
                if (phase is SessionPhase.Connected live) {
                    int st = State();
                    if (live.ViewerShown && st != 1) { live.ViewerShown = false; loginComplete = false; window.ShowGuidance("One moment...", "Checking the Annex desktop."); }
                    else if (!live.ViewerShown && st == 1 && IsViewerReadyToReveal(live, clock.ElapsedMilliseconds)) RevealConnectedViewer(live);
                } else if (phase is SessionPhase.Reconnecting rec && rec.UserInitiated && State() == 0 && clock.ElapsedMilliseconds >= rec.ReadyAt && modalDepth == 0) {
                    Connect();
                }
                if (modalDepth == 0 && (phase.Kind == PhaseKind.Idle || phase.Kind == PhaseKind.SetupRequired
                    || (phase is SessionPhase.Connected connected && connected.ViewerShown)))
                    displayConfig.Tick();
                viewerCursor.Poll(clock.ElapsedMilliseconds);
            };
            timer.Tick += delegate { long t = clock.ElapsedMilliseconds; Poll(); long took = clock.ElapsedMilliseconds - t; if (took > 300) AppLog.Write("slow poll: " + took + " ms"); };

            displayConfig = new DisplayConfigMonitor(root);
            if (File.Exists(ConfigStore.FilePath(root))) displayConfig.Reload();
            DisplaySettings initialDisplay = displayConfig.Current.Display;
            window.SetResolutionOptions(displayConfig.Current.Presets);
            window.SetAddressConfig(displayConfig.Current);
            window.AddressSelected += choice => ConfigStore.SetAddress(root, choice);
            displayConfig.AddressChanged += window.SetAddressConfig;
            window.SetDisplayResolution(initialDisplay.Width, initialDisplay.Height, initialDisplay.Scale);
            displayConfig.PresetsChanged += window.SetResolutionOptions;
            displayConfig.DisplayChanged += ApplyDisplay;
            void ReportInvalidConfig(string message)
            {
                AppLog.Write("annex.toml: " + message);
                window.ShowToast(ToastKind.Error, "Keeping current display. " + message);
            }
            displayConfig.Invalid += ReportInvalidConfig;
            if (displayConfig.LastError != null) window.Shown += delegate { ReportInvalidConfig(displayConfig.LastError); };
            window.SetBackdrop(StateStore.GetBackdrop(root));
            if (StateStore.GetHostSelection(root) == HostSelection.NoneId) {
                selection = HostSelection.NoneId;
                host = LauncherPolicy.LocalOnlySnapshot();
                window.SetDiscovery(new AgentReply { SelectionId = HostSelection.NoneId, Status = host });
            }
            bool known = Win32.ChildSessionsEnabled(out bool enabled);
            bool setupReady = known && enabled;
            phase = setupReady ? SessionPhase.Idle : SessionPhase.SetupRequired;
            var account = SignInAccount.Current(); bool gpu = HardwareGraphics.Enabled();
            AppLog.Write("start: " + WindowsVersion() + ", child sessions " + (known ? enabled.ToString() : "unknown") + ", hardware graphics policy " + gpu + ", Microsoft account " + account.MicrosoftAccount + ", Hello-only sign-in " + account.PasswordlessOnly + ", helper startup disabled " + AgentStartup.Disabled());
            if (RdpGraphicsHealth.IsPoolRestricted()) AppLog.Write(RdpGraphicsHealth.WarningMessage);
            if (setupReady && HasOrphanChild()) window.SetOrphanedSession(true);
            if (!setupReady) {
                window.SetSession("Setup required", false, false);
                window.SetHost(new HostSnapshot(HostState.Waiting, "A streaming host is optional. Set up Windows, then start the desktop.", 0));
            }
        }

        // Environment.OSVersion reports 6.2 without a compatibility manifest; the registry has the real build.
        static string WindowsVersion()
        {
            try {
                const string key = @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion";
                string build = Microsoft.Win32.Registry.GetValue(key, "CurrentBuild", "") as string ?? "";
                int.TryParse(build, NumberStyles.Integer, CultureInfo.InvariantCulture, out int number);
                return "Windows " + (number >= 22000 ? "11" : "10") + " " + Microsoft.Win32.Registry.GetValue(key, "EditionID", "") + " " + Microsoft.Win32.Registry.GetValue(key, "DisplayVersion", "") + " build " + build + "." + Microsoft.Win32.Registry.GetValue(key, "UBR", "");
            } catch (Exception) { return Environment.OSVersion.VersionString; }
        }

        public int Run()
        {
            timer.Start(); watch.Start();
            try { Application.Run(window); }
            // A menu that WinForms still tracks after the window closed must not turn a normal exit into an error.
            catch (ObjectDisposedException ex) { if (!window.IsDisposed) throw; AppLog.Write("ignored after close: " + ex.Message.Split('\n')[0]); }
            return 0;
        }

        void Show() => window.RestoreFromTray();

        void MinimizeToTray()
        {
            if (window.ParkedInTray) return;
            window.ParkToTray();
            if (!trayBalloonShown) {
                trayBalloonShown = true;
                tray.ShowBalloonTip(1500, "Annex", "Still attached in the background. Double-click the tray icon to restore the viewer.", ToolTipIcon.Info);
            }
        }

        void TryOpen(string target)
        {
            try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
            catch (Exception ex) { AppLog.Write("open failed: " + ex.Message); window.ShowToast(ToastKind.Error, "Could not open the link or file. See launcher.log."); }
        }

        int State()
        {
            try { return ocx == null ? 0 : (int)ocx.Connected; }
            catch (Exception ex) { AppLog.Write("RDP state: " + ex.Message); return 0; }
        }

        bool StillConnected(uint session) =>
            phase.Kind == PhaseKind.Connected && session != 0 && State() == 1
            && Win32.WTSGetChildSessionId(out uint actual) && actual == session
            && PeerIdentity.IsTarget(actual, (uint)NativeProcess.CurrentSession(), Win32.WTSGetActiveConsoleSessionId());

        uint FocusedChild() =>
            phase is SessionPhase.Connected live && live.ViewerShown && modalDepth == 0
            && window.InputMode == ViewerInputMode.Takeover && !window.ParkedInTray
            && rdp != null && rdp.Visible && rdp.ContainsFocus && Win32.GetForegroundWindow() == window.Handle ? live.Child : 0;

        void DisposeRdp()
        {
            viewerCursor.Stop();
            if (disconnectEvents != null) { try { disconnectEvents.Disconnect(); } catch { } disconnectEvents = null; }
            if (rdp != null) {
                try { if (!window.IsDisposed) window.DetachViewer(rdp); rdp.Dispose(); } catch { }
                rdp = null; ocx = null; scale = null;
            }
        }

        void PromptCustomResolution()
        {
            if (phase.IsEnding || window.IsDisposed) return;
            DisplaySettings current = displayConfig.Current.Display;
            CustomResolutionResult chosen = RunModal(() => AnnexDialog.PromptResolution(window, current.Width, current.Height, ResolutionPresets.FormatAspectRatio));
            if (chosen == null || phase.IsEnding || window.IsDisposed) return;
            if (chosen.SaveToPresets) {
                try { ConfigStore.AddPreset(root, chosen.Width, chosen.Height, current.Scale); }
                catch (Exception ex) { AppLog.Write("annex.toml save: " + ex.Message); }
            }
            ApplyDisplayPreset(new ResolutionPreset(chosen.Width, chosen.Height, "", current.Scale));
        }

        void EditResolutionPresets()
        {
            try { TryOpen(ConfigStore.EnsureFile(root)); }
            catch (Exception ex) { AppLog.Write("annex.toml open: " + ex.Message); window.ShowToast(ToastKind.Error, "Could not open annex.toml: " + ex.Message); }
        }

        bool encodingBackdrop;
        int backdropVersion;

        // Only an explicit reconnect needs a fresh frame for the transition.
        void CaptureBackdropSnapshot()
        {
            if (rdp == null || State() != 1 || !window.Visible || window.ParkedInTray) return;
            backdropVersion++;
            using (var raw = rdp.CaptureViewerFrame())
                if (raw != null) SaveBackdrop(RdpBox.EncodeBackdrop(raw));
        }

        async void RefreshBackdrop(SessionPhase.Connected live)
        {
            if (encodingBackdrop || rdp == null || State() != 1 || !window.Visible || window.ParkedInTray) return;
            int version = backdropVersion;
            encodingBackdrop = true;
            try {
                var raw = rdp.CaptureViewerFrame();
                if (raw == null) return;
                byte[] png = await Task.Run(() => { using (raw) return RdpBox.EncodeBackdrop(raw); });
                if (version == backdropVersion && ReferenceEquals(phase, live) && !window.IsDisposed)
                    SaveBackdrop(png);
            } catch (Exception ex) { AppLog.Write("background snapshot: " + ex.Message); }
            finally { encodingBackdrop = false; }
        }

        void SaveBackdrop(byte[] png)
        {
            if (png == null) return;
            try { StateStore.SetBackdrop(root, png); } catch (Exception ex) { AppLog.Write("annex.state backdrop: " + ex.Message); }
            if (phase is SessionPhase.Connected live) live.LastBackdropAt = clock.ElapsedMilliseconds;
            window.SetBackdrop(png);
        }

        void ApplyDisplayPreset(ResolutionPreset preset)
        {
            try {
                ConfigStore.SetDisplay(root, new DisplaySettings(preset.Width, preset.Height, preset.Scale));
                displayConfig.Reload();
            } catch (Exception ex) { window.ShowToast(ToastKind.Error, "Could not save annex.toml: " + ex.Message); }
        }

        void ApplyDisplay(DisplaySettings updated)
        {
            try {
                // An explicit reset needs the original RDP scale properties restored on connect.
                bool live = updated.Scale != DisplaySettings.AutoScale && State() == 1 && ocx != null;
                if (live && rdp != null)
                    window.ChangeLiveResolution(updated, rdp.CaptureViewerFrame);
                else
                    window.SetDisplayResolution(updated.Width, updated.Height, updated.Scale);
                if (live) {
                    try {
                        uint desktopScale = (uint)updated.Scale;
                        // Proportional 96-DPI physical mm required by IMsRdpClient9::UpdateSessionDisplaySettings.
                        uint physW = (uint)Math.Max(10, Math.Min(10000, (int)Math.Round(updated.Width * 25.4 / 96.0)));
                        uint physH = (uint)Math.Max(10, Math.Min(10000, (int)Math.Round(updated.Height * 25.4 / 96.0)));
                        ocx.UpdateSessionDisplaySettings((uint)updated.Width, (uint)updated.Height, physW, physH, 0u, desktopScale, 100u);
                        rdp?.RefreshSmartSizing();
                        return;
                    } catch (Exception ex) { AppLog.Write("in-place display update failed, reconnecting: " + ex.Message); }
                }
                if (State() != 0) Reconnect();
            } catch (Exception ex) { window.ShowToast(ToastKind.Error, "Could not apply display: " + ex.Message); }
        }

        void CancelConnect()
        {
            if (phase.Kind != PhaseKind.Connecting && phase.Kind != PhaseKind.Reconnecting) return;
            try { if (State() != 0) ocx.Disconnect(); } catch { }
            ResetToDisconnectedUi();
            phase = State() == 0 ? SessionPhase.Idle : SessionPhase.Canceling;
        }

        void Connect()
        {
            if (phase.Kind == PhaseKind.Connected) {
                Show();
                if (window.InputMode == ViewerInputMode.Takeover) rdp?.FocusInput();
                return;
            }
            if (phase.Kind == PhaseKind.Canceling) { if (State() != 0) return; phase = SessionPhase.Idle; }
            if (!phase.CanConnect || State() != 0) return;

            string account = Environment.MachineName + @"\" + Environment.UserName;
            if (password == null) password = Program.LoadPassword();
            bool unverified = false;
            if (password == null) {
                phase = SessionPhase.Prompting;
                string entered = RunModal(() => Program.PromptPassword(window, account));
                if (phase.Kind != PhaseKind.Prompting || window.IsDisposed) return;
                if (entered == null) { phase = SessionPhase.Idle; return; }
                password = entered;
                // Saved only once it has signed in (see Poll), so a typo is never remembered.
                unverified = true;
            }
            revealOnConnect = phase.Kind != PhaseKind.Reconnecting;
            disconnectReason = 0; loginComplete = false;
            phase = new SessionPhase.Connecting(clock.ElapsedMilliseconds, unverified);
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
                                window.BeginInvoke(new Action(() => {
                                    if (window.IsDisposed) return;
                                    rdp?.RefreshSmartSizing();
                                    window.RemoteDesktopResized(w, h);
                                }));
                            },
                            delegate {
                                loginComplete = true;
                                if (window.IsDisposed || !window.IsHandleCreated) return;
                                window.BeginInvoke(new Action(delegate {
                                    if (window.IsDisposed || State() != 1) return;
                                    if (phase.Kind == PhaseKind.Connecting || phase.Kind == PhaseKind.Reconnecting) Poll();
                                    else if (phase is SessionPhase.Connected live && !live.ViewerShown) RevealConnectedViewer(live);
                                }));
                            }), typeof(IRdpClientEvents));
                    } catch (Exception ex) { AppLog.Write("disconnect events: " + ex.Message); }
                    scale = new RdpScaleSettings(name => { ((IMsRdpExtendedSettings)ocx).get_Property(name, out object v); return v; }, (name, v) => ((IMsRdpExtendedSettings)ocx).put_Property(name, ref v));
                }
                void TrySet(Action apply) { try { apply(); } catch { } }
                void SetExt(string name, object val) { object v = val; ((IMsRdpExtendedSettings)ocx).put_Property(name, ref v); }

                ocx.Server = "localhost"; ocx.UserName = account; ocx.AdvancedSettings2.ClearTextPassword = password;
                DisplaySettings display = displayConfig.Current.Display;
                window.SetDisplayResolution(display.Width, display.Height, display.Scale);
                ocx.DesktopWidth = display.Width; ocx.DesktopHeight = display.Height;
                TrySet(() => ocx.AdvancedSettings2.SmartSizing = true);
                try { scale.Apply(display.Scale); } catch (Exception ex) { AppLog.Write("scale: " + ex.Message); }
                TrySet(() => ocx.ColorDepth = 32);
                try { ocx.AdvancedSettings9.EnableCredSspSupport = true; } catch { TrySet(() => ocx.AdvancedSettings7.EnableCredSspSupport = true); }
                TrySet(() => ocx.AdvancedSettings9.AuthenticationLevel = 0);
                TrySet(() => ocx.AdvancedSettings9.EnableAutoReconnect = true);
                TrySet(() => ocx.AdvancedSettings9.GrabFocusOnConnect = false);
                // Disable unused RDP device redirection channels (keep audio redirection intact for local playback and Sunshine/Apollo capture).
                TrySet(() => ocx.AdvancedSettings9.RedirectPrinters = false);
                TrySet(() => ocx.AdvancedSettings9.RedirectDrives = false);
                TrySet(() => ocx.AdvancedSettings9.RedirectPorts = false);
                TrySet(() => ocx.AdvancedSettings9.RedirectSmartCards = false);
                TrySet(() => ocx.AdvancedSettings9.RedirectPOSDevices = false);
                SetExt("ConnectToChildSession", true);
                // Share the uncompressed framebuffer locally instead of H.264 encode/decode; EnableZoom lets SmartSizing scale UP cleanly.
                TrySet(() => SetExt("EnableFrameBufferRedirection", true));
                TrySet(() => SetExt("EnableHardwareMode", true));
                TrySet(() => SetExt("EnableZoom", true));
                // Automatic RDP capture mistakes a guest-drawn pointer for a game lock; ViewerCursor registers raw input only for confirmed locks.
                try { SetExt("AllowRelativeMouseMode", false); }
                catch (Exception ex) { AppLog.Write("AllowRelativeMouseMode: " + ex.Message); }

                window.SetSession("Connecting...", false, true);
                window.ShowGuidance("Connecting...", "Opening your Annex desktop. This takes a few seconds.");
                window.FlushStagePaint();
                long started = clock.ElapsedMilliseconds;
                RdpInputSettings.Connect(ocx, new Action<string>(message => { AppLog.Write(message); window.ShowToast(ToastKind.Warning, message); }));
                AppLog.Write("connect call took " + (clock.ElapsedMilliseconds - started) + " ms");
            } catch (Exception ex) {
                AppLog.Write("connect failed: " + ex);
                if (phase.Kind != PhaseKind.Exiting) {
                    phase = SessionPhase.Idle;
                    window.SetSession("Connection failed", false, true);
                    window.ShowToast(ToastKind.Error, "Check your Windows password, session support, and launcher.log, then try again.");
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
                    phase = new SessionPhase.Reconnecting(true, clock.ElapsedMilliseconds + 350);
                    window.SetSession("Reconnecting...", false, true);
                    window.ShowGuidance("Reconnecting...", "Checking the Annex desktop.");
                } else { phase = SessionPhase.Idle; Connect(); }
            } catch (Exception ex) { phase = SessionPhase.Idle; window.ShowToast(ToastKind.Error, "Reconnect failed: " + ex.Message); }
        }

        void Poll()
        {
            long now = clock.ElapsedMilliseconds;
            switch (phase) {
                case SessionPhase.SigningOut signing:
                    // Wait for the viewer to drop the signed-out desktop (force it after 15 s), then offer a fresh start.
                    if (State() != 0 && now - signing.StartedAt > 15000) try { ocx.Disconnect(); } catch { }
                    if (State() == 0) ReturnToIdle();
                    return;

                case SessionPhase _ when phase.Kind == PhaseKind.Canceling:
                    if (State() == 0) { phase = SessionPhase.Idle; window.SetOrphanedSession(HasOrphanChild()); }
                    return;

                case SessionPhase _ when phase.Kind == PhaseKind.Idle:
                    window.SetOrphanedSession(HasOrphanChild());
                    return;

                case SessionPhase.Reconnecting rec: {
                    int st = State();
                    if (st == 1) { var live = new SessionPhase.Connected(now); phase = live; PollConnected(live, now); }
                    else if (st != 0) window.SetSession("Connecting...", false, true);
                    else {
                        window.SetOrphanedSession(HasOrphanChild());
                        window.SetSession("Reconnecting...", false, true);
                        if (now >= rec.ReadyAt && modalDepth == 0) Connect();
                    }
                    return;
                }

                case SessionPhase.Connecting connecting: {
                    int st = State();
                    if (st == 1) {
                        if (connecting.PasswordUnverified && !Program.SavePassword(password))
                            window.ShowToast(ToastKind.Warning, "Signed in, but the password could not be saved.");
                        var live = new SessionPhase.Connected(now); phase = live; PollConnected(live, now);
                    } else if (st == 0) {
                        if (SignInFailure.IsSignInFailure(disconnectReason)) { SignInRefused(disconnectReason, connecting.PasswordUnverified); return; }
                        if (connecting.SawRdpProgress && HandleDisconnect(false)) return;
                        if (connecting.PasswordUnverified && now - connecting.StartedAt > 3000) { SignInRefused(0, true); return; }
                        window.SetOrphanedSession(HasOrphanChild());
                        if (now - connecting.StartedAt > 6000) { phase = new SessionPhase.Reconnecting(false, now); Connect(); }
                    } else {
                        connecting.SawRdpProgress = true;
                        window.SetSession("Connecting...", false, true);
                    }
                    return;
                }

                case SessionPhase.Connected live: {
                    int st = State();
                    if (st == 1) { PollConnected(live, now); return; }
                    loginComplete = false;
                    if (live.ViewerShown) {
                        live.ViewerShown = false;
                        window.ShowGuidance("Reconnecting...", "The viewer lost its connection. Your Annex desktop and its apps keep running.");
                    }
                    if (st != 0) { window.SetSession("Connecting...", false, true); return; }
                    uint oldChild = live.Child; live.Child = 0;
                    requests.Update(0, false); rpc.ClearPending();
                    if (appWindow != null && !appWindow.IsDisposed) appWindow.SetAvailable(false);
                    UpdateHostForChild(oldChild, 0);
                    if (HandleDisconnect(true)) return;
                    phase = new SessionPhase.Reconnecting(false, now + 6000);
                    window.SetOrphanedSession(HasOrphanChild());
                    window.SetSession("Reconnecting...", false, true);
                    return;
                }
            }
        }

        bool IsViewerReadyToReveal(SessionPhase.Connected live, long now) =>
            loginComplete || (rdp != null && rdp.HasOutputSurface()) || now - live.ConnectedAt >= 1200;

        void RevealConnectedViewer(SessionPhase.Connected live)
        {
            if (live.ViewerShown) return;
            live.ViewerShown = true;
            window.RevealViewer(revealOnConnect && rdp != null ? rdp.CaptureViewerFrame : (Func<Bitmap>)null);
            revealOnConnect = false;
            RdpInputSettings.Apply(ocx, window.InputMode == ViewerInputMode.Takeover);
        }

        void PollConnected(SessionPhase.Connected live, long now)
        {
            // Keep the dark booting stage up until RDP logon / output surface is ready (never flashing blank/white).
            if (!live.ViewerShown && IsViewerReadyToReveal(live, now)) RevealConnectedViewer(live);
            if (live.ViewerShown && !window.Revealing && (live.LastBackdropAt == 0 || now - live.LastBackdropAt > 45000)) RefreshBackdrop(live);
            window.SetOrphanedSession(false);
            uint actual = (Win32.WTSGetChildSessionId(out uint found) && PeerIdentity.IsTarget(found, (uint)NativeProcess.CurrentSession(), Win32.WTSGetActiveConsoleSessionId())) ? found : 0;
            UpdateHostForChild(live.Child, actual);
            if (actual != 0 && actual != live.Child) {
                live.ChildSince = now; live.SyncedNoneChild = 0;
                SessionEnvironment.TryPrepareChildSession((int)actual);
            }
            requests.Update(actual, actual != 0);
            live.Child = actual;
            if (appWindow != null && !appWindow.IsDisposed) appWindow.SetAvailable(actual != 0);
            window.SetSession("Connected", true, true);
            if (actual != 0 && !rpc.IsBusy && modalDepth == 0 && (selection != HostSelection.NoneId || live.SyncedNoneChild != actual))
                DispatchAgent(AgentOperation.Host(new AgentRequest { Command = "STATUS" }, true));
        }

        void UpdateHostForChild(uint oldChild, uint newChild)
        {
            HostSnapshot pending = LauncherPolicy.ForSession(host, oldChild, newChild, selection == HostSelection.NoneId);
            if (!ReferenceEquals(host, pending)) { host = pending; window.SetHost(host); }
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
                            if (!op.Quiet && (host.State == HostState.Error || host.State == HostState.Unavailable)) window.ShowToast(ToastKind.Error, host.Message);
                            else if (!op.Quiet && !string.IsNullOrEmpty(reply.Diagnostic)) window.ShowToast(ToastKind.Warning, reply.Diagnostic);
                            break;
                        case AgentOpKind.QuickAppsRefresh:
                            knownApps = reply.Apps ?? Array.Empty<AgentApp>();
                            window.SetQuickApps(knownApps, reply.AppDiagnostic);
                            break;
                        case AgentOpKind.QuickAppLaunch:
                            if (reply.Apps != null && reply.Apps.Length > 0) { knownApps = reply.Apps; window.SetQuickApps(knownApps, ""); }
                            AppLog.Write("App launch: " + reply.AppLaunchDetail);
                            if (!string.IsNullOrEmpty(reply.AppDiagnostic)) window.ShowToast(ToastKind.Error, reply.AppDiagnostic);
                            break;
                        case AgentOpKind.AppPicker:
                            if (reply.Apps != null && reply.Apps.Length > 0) { knownApps = reply.Apps; window.SetQuickApps(knownApps, ""); }
                            if (picker != null && !picker.IsDisposed) picker.SetApps(reply.Apps, op.Request.Command == "LAUNCH_APP" ? reply.AppLaunchDetail : reply.AppDiagnostic);
                            break;
                    }
                }
            } catch (Exception ex) {
                if (!window.IsDisposed && !phase.IsEnding) {
                    if (op.Kind == AgentOpKind.Host) {
                        if (!op.Quiet) window.ShowToast(ToastKind.Error, "Host check failed: " + ex.Message);
                        else if (!AgentStarting && requests.Accepts(token, target)) { host = new HostSnapshot(HostState.Unavailable, ex.Message, 0); window.SetHost(host); }
                    } else if (op.Kind == AgentOpKind.QuickAppsRefresh && knownApps.Length == 0) window.SetQuickApps(Array.Empty<AgentApp>(), ex.Message);
                    else if (op.Kind == AgentOpKind.QuickAppLaunch) window.ShowToast(ToastKind.Error, "Could not launch app: " + ex.Message);
                    else if (op.Kind == AgentOpKind.AppPicker && picker != null && !picker.IsDisposed) picker.SetApps(Array.Empty<AgentApp>(), ex.Message);
                }
            } finally {
                if (!op.Quiet && !window.IsDisposed) window.SetBusy(false);
                next = rpc.Finish();
            }
            if (phase.IsEnding || window.IsDisposed) return;
            if (next != null) DispatchAgent(next);
            else if (rpc.TakeAutoStart()) StartHost();
        }

        void ApplyHostReply(AgentRequest request, AgentReply result, uint requestedChild)
        {
            bool agentDown = result.Status.State == HostState.Unavailable || result.Status.State == HostState.Checking;
            if (agentDown && (result.Hosts == null || result.Hosts.Length == 0) && knownHosts.Length > 0) result.Hosts = knownHosts;
            if (agentDown && string.IsNullOrEmpty(result.SelectionId) && !string.IsNullOrEmpty(selection)) result.SelectionId = selection;
            selection = result.SelectionId; requests.Select(selection);
            knownHosts = result.Hosts ?? Array.Empty<AgentHost>();
            if (phase is SessionPhase.Connected live && selection == HostSelection.NoneId && result.Status.State != HostState.Unavailable)
                live.SyncedNoneChild = requestedChild;
            // The helper starts with the new desktop sign-in; give it a minute before calling it unavailable.
            if (result.Status.State == HostState.Unavailable && AgentStarting && result.Status.Message != AgentClient.OutdatedAgent) {
                result.Status = new HostSnapshot(HostState.Checking, "Starting the Annex helper in the new desktop...", 0);
                result.Diagnostic = "";
            }
            host = result.Status; window.SetDiscovery(result);
            if ((request.Command == "STATUS" || request.Command == "SELECT_HOST") && autoStart.ShouldStart(requestedChild, selection, host.State, true) && LauncherPolicy.CanStartHost(host, true))
                rpc.DeferAutoStart();
        }

        void StartHost()
        {
            uint target = ActiveChild;
            if (string.IsNullOrEmpty(selection) || selection == HostSelection.NoneId || !StillConnected(target) || !LauncherPolicy.CanStartHost(host, true)) return;
            autoStart.Suppress(target, selection);
            DispatchAgent(AgentOperation.Host(new AgentRequest { Command = "START_HOST", SelectionId = selection }, false));
        }

        async void DiscoverBeforeConnect()
        {
            try {
                var found = await Task.Run(() => HostDiscovery.Find(root, new NativeHostDiscovery()));
                if (window.IsDisposed || (phase.Kind != PhaseKind.Idle && phase.Kind != PhaseKind.SetupRequired) || State() != 0) return;
                var localHosts = new List<AgentHost>();
                preconnectHostIds.Clear();
                foreach (HostInstallation inst in found.Installations) {
                    if (!HostSelection.Usable(inst)) continue;
                    string preId = HostProfiles.Digest("preconnect|" + inst.Id);
                    preconnectHostIds[preId] = inst.Id;
                    localHosts.Add(new AgentHost { Id = preId, Name = inst.DisplayName, Path = HostInstallation.Limit(inst.ExecutablePath, 1024), Version = inst.Version });
                }
                knownHosts = localHosts.ToArray();
                string saved = StateStore.GetHostSelection(root), diag = HostInstallation.Limit(string.Join(" ", found.Diagnostics), 512);
                if (saved == HostSelection.NoneId) {
                    selection = HostSelection.NoneId; host = LauncherPolicy.LocalOnlySnapshot();
                    window.SetDiscovery(new AgentReply { SelectionId = HostSelection.NoneId, Hosts = knownHosts, Status = host, Diagnostic = diag });
                } else {
                    var choice = HostSelection.Choose(found.Installations, saved, null);
                    string preSel = choice.Selected != null ? HostProfiles.Digest("preconnect|" + choice.Selected.Id) : (knownHosts.Length == 0 ? HostSelection.NoneId : "");
                    window.SetDiscovery(new AgentReply { SelectionId = preSel, Hosts = knownHosts, Status = LauncherPolicy.DiscoverySnapshot(found, false), Diagnostic = diag });
                }
                string registered = InstallationIdentity.Load();
                if (registered != null && !InstallationIdentity.SameRoot(registered, root))
                    window.ShowToast(ToastKind.Error, "Annex is registered in another folder. Check Apps in Troubleshoot.");
            } catch (Exception ex) { if (!window.IsDisposed) window.ShowToast(ToastKind.Error, "Host discovery did not finish: " + ex.Message); }
        }

        // Downloads portable Sunshine via scripts\install-sunshine.ps1 in a visible window (the EXE itself never downloads programs).
        async void InstallSunshine()
        {
            if (installing || phase.IsEnding) return;
            if (!RunModal(() => AnnexDialog.Ask(window, "Install Sunshine?", "Annex downloads the latest portable Sunshine from LizardByte on GitHub, checks it, and puts it in this Annex folder. It does not touch your main host. Windows asks once for administrator approval.", "Install", "Cancel", false)) || phase.IsEnding || window.IsDisposed) return;
            installing = true;
            var progress = new InstallWindow("Installing Sunshine");
            void SafeUi(Action act)
            {
                try { if (!progress.IsDisposed && progress.IsHandleCreated) progress.BeginInvoke(new Action(() => { if (!progress.IsDisposed) act(); })); }
                catch (ObjectDisposedException) { } catch (InvalidOperationException) { }
            }
            try {
                var start = new ProcessStartInfo("powershell.exe", "-NoProfile -ExecutionPolicy Bypass -File \"" + Path.Combine(root, "scripts", "install-sunshine.ps1") + "\" -Report") {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = root
                };
                using (var process = new Process { StartInfo = start, EnableRaisingEvents = true }) {
                    bool canceled = false, started = false;
                    progress.CancelRequested += delegate { canceled = true; if (started) try { if (!process.HasExited) process.Kill(); } catch { } };
                    process.OutputDataReceived += (s, e) => { if (e.Data != null) SafeUi(() => progress.Report(e.Data)); };
                    process.ErrorDataReceived += (s, e) => { if (!string.IsNullOrEmpty(e.Data)) AppLog.Write("install-sunshine: " + e.Data); };
                    Task<int> finished = null;
                    progress.Shown += delegate {
                        if (canceled) { progress.Finish(false, "Installation canceled."); return; }
                        try { process.Start(); started = true; process.BeginOutputReadLine(); process.BeginErrorReadLine(); }
                        catch (Exception ex) { progress.Finish(false, "Could not start PowerShell: " + ex.Message); return; }
                        finished = Task.Run(() => { process.WaitForExit(); return process.ExitCode; });
                        _ = finished.ContinueWith(t => {
                            if (t.IsFaulted && t.Exception != null) AppLog.Write("install-sunshine wait failed: " + t.Exception.GetBaseException().Message);
                            int code = (!t.IsFaulted && !t.IsCanceled) ? t.Result : -1;
                            SafeUi(() => {
                                if (progress.Finished) return;
                                if (canceled || t.IsCanceled) progress.Finish(false, "Installation canceled.");
                                else if (t.IsFaulted) progress.Finish(false, "The installer stopped unexpectedly; see launcher.log.");
                                else progress.Finish(code == 0, code == 0 ? "Sunshine is ready." : "The installer stopped unexpectedly; see launcher.log.");
                            });
                        });
                    };
                    RunModal(() => progress.ShowDialog(window));
                    if (finished != null) try { await finished; } catch (Exception ex) { AppLog.Write("install-sunshine exit wait: " + ex.Message); }
                }
                if (window.IsDisposed || phase.IsEnding) return;
                if (StillConnected(ActiveChild)) DispatchAgent(AgentOperation.Host(new AgentRequest { Command = "STATUS" }, false));
                else DiscoverBeforeConnect();
            } catch (Exception ex) { if (!window.IsDisposed) window.ShowToast(ToastKind.Error, "Could not start the Sunshine installer: " + ex.Message); }
            finally { installing = false; progress.Dispose(); }
        }

        void Troubleshoot()
        {
            if (modalDepth != 0 || phase.IsEnding || phase.Kind == PhaseKind.Prompting) return;
            if (window.ParkedInTray || !window.Visible || window.WindowState == FormWindowState.Minimized) Show();
            using (var dialog = new TroubleshootWindow(new Troubleshooting(root, client),
                () => StillConnected(ActiveChild) ? ActiveChild : 0)) {
                DialogResult result = RunModal(() => dialog.ShowDialog(window));
                if (window.IsDisposed || phase.IsEnding) return;
                if (phase.Kind == PhaseKind.SetupRequired && Win32.ChildSessionsEnabled(out bool enabled) && enabled) {
                    phase = SessionPhase.Idle;
                    window.SetSession("Ready", false, true);
                }
                if (result == DialogResult.OK && dialog.ReconnectTarget != 0) {
                    if (StillConnected(dialog.ReconnectTarget)) Reconnect();
                    else window.ShowToast(ToastKind.Warning, "The desktop changed. Check the connection again.");
                }
            }
        }

        string PickExe(IWin32Window owner, string title, string filter, uint targetChild)
        {
            var approval = new SessionConfirmation(requests, targetChild);
            using (var picker = new OpenFileDialog { Title = title, Filter = filter, CheckFileExists = true }) {
                DialogResult result = RunModal(() => picker.ShowDialog(owner));
                return result == DialogResult.OK && approval.CanProceed(ActiveChild) && StillConnected(ActiveChild) ? picker.FileName : null;
            }
        }

        void BrowseHost()
        {
            uint target = ActiveChild;
            if (rpc.IsBusy || !StillConnected(target)) return;
            string path = PickExe(window, "Choose Sunshine, Apollo or VibePollo", "Streaming host executable (*.exe)|*.exe", target);
            if (path == null) return;
            try { var chosen = HostDiscovery.FromExecutable(path, new NativeHostDiscovery()); StateStore.SetHostSelection(root, chosen.Id); requests.Select("browsed:" + chosen.Id); selection = ""; DispatchAgent(AgentOperation.Host(new AgentRequest { Command = "STATUS" }, false)); }
            catch (Exception ex) { window.ShowToast(ToastKind.Error, ex.Message); }
        }

        void OpenApps()
        {
            if (!StillConnected(ActiveChild)) return;
            if (appWindow != null && !appWindow.IsDisposed) { appWindow.Activate(); return; }
            appWindow = new AppWindow();
            appWindow.FormClosed += delegate { appWindow = null; };
            appWindow.RefreshRequested += delegate { DispatchAgent(AgentOperation.AppPicker(new AgentRequest { Command = "LIST_APPS" })); };
            appWindow.LaunchRequested += id => DispatchAgent(AgentOperation.AppPicker(new AgentRequest { Command = "LAUNCH_APP", AppId = id }));
            appWindow.BrowseRequested += delegate {
                string path = PickExe(appWindow, "Choose an installed app or game", "Windows application (*.exe)|*.exe", ActiveChild);
                if (path != null) DispatchAgent(AgentOperation.AppPicker(new AgentRequest { Command = "REGISTER_APP", ExecutablePath = path }));
            };
            appWindow.Show(window);
            DispatchAgent(AgentOperation.AppPicker(new AgentRequest { Command = "LIST_APPS" }));
        }

        void RefreshQuickApps()
        {
            if (phase.IsEnding || !StillConnected(ActiveChild)) return;
            window.SetQuickApps(knownApps.Length > 0 ? knownApps : Array.Empty<AgentApp>(), knownApps.Length > 0 ? "" : "Loading apps...");
            DispatchAgent(AgentOperation.QuickAppsRefresh());
        }

        void LaunchQuickApp(string appId)
        {
            if (phase.IsEnding || string.IsNullOrEmpty(appId) || !StillConnected(ActiveChild)) return;
            DispatchAgent(AgentOperation.QuickAppLaunch(appId));
        }

        // A failed attachment must never sign out a desktop with unsaved work.
        bool HandleDisconnect(bool wasConnected)
        {
            int reason = -1;
            try { reason = (int)ocx.ExtendedDisconnectReason; } catch { }
            AppLog.Write("viewer disconnected, extended reason " + reason);
            if (!wasConnected && (reason == 12 || reason == 18 || reason == 5) && HasOrphanChild()) {
                ReturnToIdle();
                window.ShowGuidance("Could not resume this desktop", "Try Resume desktop again. End session closes all its apps.");
                return true;
            }
            if (reason != 2 && reason != 12) return false;
            ReturnToIdle();
            return true;
        }

        // Windows refused the sign-in (reason from the viewer, 0 if unknown). Never retry it on a timer: a stale
        // saved password would be sent every few seconds and can lock the account.
        void SignInRefused(int reason, bool passwordWasUnverified)
        {
            bool cleared = false;
            if (passwordWasUnverified) password = null;
            else if (SignInFailure.ForgetPassword(reason)) { password = null; cleared = Program.ClearPassword(); }
            AppLog.Write("sign-in refused (reason " + reason + ")" + (passwordWasUnverified ? "; the new password was not saved" : cleared ? "; saved password removed" : ""));
            disconnectReason = 0; phase = SessionPhase.Idle;
            bool locked = reason == SignInFailure.AccountLockedOut;
            window.SetSession("Sign-in failed", false, true);
            window.ShowGuidance(locked ? "Account locked for now" : "That password didn't work", SignInAccount.Current().FailureHelp(Environment.MachineName + "\\" + Environment.UserName, reason));
            window.ShowToast(ToastKind.Error, cleared ? "Sign-in failed. The saved password was removed; Annex asks for it next time." : "Sign-in failed. Nothing was saved.");
        }

        void ResetToDisconnectedUi()
        {
            disconnectReason = 0; loginComplete = false;
            requests.Update(0, false); rpc.ClearPending();
            host = selection == HostSelection.NoneId ? LauncherPolicy.LocalOnlySnapshot() : new HostSnapshot(HostState.Waiting, "Start the Annex desktop to check its host.", 0);
            window.SetHost(host); window.SetEnding(false);
            window.SetSession("Not connected", false, true);
            window.ShowGuidance("", "");
            if (appWindow != null && !appWindow.IsDisposed) appWindow.Close();
        }

        void ReturnToIdle()
        {
            phase = SessionPhase.Idle;
            try { if (State() != 0) ocx.Disconnect(); } catch { }
            ResetToDisconnectedUi();
        }

        void EndSession()
        {
            if (phase.IsEnding || phase.Kind == PhaseKind.Prompting || modalDepth > 0) return;
            uint liveChild = StillConnected(ActiveChild) ? ActiveChild : 0;
            if (liveChild == 0 && !HasOrphanChild()) return;
            var approval = liveChild != 0 ? new SessionConfirmation(requests, liveChild) : null;
            if (liveChild != 0 && !approval.CanProceed(liveChild)) return;
            if (window.ParkedInTray) window.RestoreFromTray();
            if (!RunModal(() => AnnexDialog.Ask(window, "End the Annex session?", "This signs out the Annex desktop. Games and apps running in it will close. Annex stays open so you can start a new one.", "Sign out", "Cancel", true)) || phase.IsEnding) return;
            if (liveChild != 0 && (!approval.CanProceed(ActiveChild) || !StillConnected(approval.Child))) {
                window.ShowToast(ToastKind.Warning, "The desktop connection changed. Review it and choose End session again.");
                return;
            }
            if (liveChild == 0) { Program.LogoffAllUserChildSessions(true); window.SetOrphanedSession(false); ReturnToIdle(); return; }
            SessionPhase previousPhase = phase;
            phase = new SessionPhase.SigningOut(clock.ElapsedMilliseconds);
            requests.Update(0, false); rpc.ClearPending(); window.SetEnding(true);
            // Cover the viewer first: it paints white while the desktop signs out.
            window.ShowGuidance("Signing out...", "Closing the Annex desktop and the apps running in it."); window.FlushStagePaint();
            try {
                new ChildSessionController(Program.GetChildSessionId, Program.LogoffChildSession).EndConfirmedSession(approval.Child, (uint)NativeProcess.CurrentSession(), Win32.WTSGetActiveConsoleSessionId());
            } catch (Exception ex) {
                phase = previousPhase; window.SetEnding(false);
                if (phase is SessionPhase.Connected restored) { restored.ViewerShown = true; window.RevealViewer(); }
                AppLog.Write("signout failed: " + ex.Message);
                RunModal(() => AnnexDialog.Tell(window, "Could not sign out", ex.Message, true));
            }
        }

        public void Dispose()
        {
            DisposeRdp();
            displayConfig.Dispose();
            detachSignal.Dispose();
            requests.Close(); timer.Dispose(); watch.Dispose(); tray.Dispose(); menu.Font.Dispose(); menu.Dispose(); window.Dispose();
            ownedTrayIcon?.Dispose();
            if (ownedIcon != null) { if (ReferenceEquals(Theme.AppIcon, ownedIcon)) Theme.AppIcon = null; ownedIcon.Dispose(); }
        }
    }
}
