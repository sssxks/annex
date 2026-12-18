using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Annex.Platform;
using Annex.Core;
using Annex.Hud;

[assembly: AssemblyTitle("Annex")]
[assembly: AssemblyProduct("Annex")]
[assembly: AssemblyDescription("Annex")]
[assembly: InternalsVisibleTo("Annex.Tests")]

namespace Annex.App
{
    [ComImport, Guid("302D8188-0052-4807-806A-362B628F9AC5"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMsRdpExtendedSettings
    {
        void put_Property([MarshalAs(UnmanagedType.BStr)] string name, ref object value);
        void get_Property([MarshalAs(UnmanagedType.BStr)] string name, out object value);
    }

    // Non-scriptable RDP client settings. Only AllowPromptingForCredentials is used; the placeholders keep
    // the vtable layout of mstscax.dll's typelib (slots exclude IUnknown's three).
    [ComImport, Guid("4F6996D5-D7B1-412C-B0FF-063718566907"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMsRdpClientNonScriptable5
    {
        void _00(); void _01(); void _02(); void _03(); void _04(); void _05(); void _06(); void _07(); void _08(); void _09();
        void _10(); void _11(); void _12(); void _13(); void _14(); void _15(); void _16(); void _17(); void _18(); void _19();
        void _20(); void _21(); void _22(); void _23(); void _24(); void _25(); void _26(); void _27(); void _28(); void _29();
        void _30(); void _31(); void _32(); void _33(); void _34(); void _35(); void _36(); void _37(); void _38(); void _39();
        void _40(); void _41(); void _42(); void _43(); void _44(); void _45(); void _46(); void _47(); void _48(); void _49();
        void _50(); void _51(); void _52(); void _53(); void _54(); void _55(); void _56(); void _57(); void _58(); void _59();
        void put_AllowPromptingForCredentials([MarshalAs(UnmanagedType.VariantBool)] bool value);
        void get_AllowPromptingForCredentials([MarshalAs(UnmanagedType.VariantBool)] out bool value);
    }

    [ComImport, Guid("336D5562-EFA8-482E-8CB3-C5C0FC7A7DB6"), InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
    public interface IRdpClientEvents
    {
        [DispId(3)] void OnLoginComplete();
        [DispId(4)] void OnDisconnected(int reason);
        [DispId(12)] void OnRemoteDesktopSizeChange(int width, int height);
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    public sealed class RdpEventSink : IRdpClientEvents
    {
        readonly Action<int> onDisconnect;
        readonly Action<int, int> onSizeChange;
        readonly Action onLoginComplete;
        public RdpEventSink(Action<int> handler, Action<int, int> onSizeChange = null, Action onLoginComplete = null)
        {
            onDisconnect = handler; this.onSizeChange = onSizeChange; this.onLoginComplete = onLoginComplete;
        }
        public void OnLoginComplete() => onLoginComplete?.Invoke();
        public void OnDisconnected(int reason) => onDisconnect?.Invoke(reason);
        public void OnRemoteDesktopSizeChange(int width, int height) => onSizeChange?.Invoke(width, height);
    }

    public class RdpBox : AxHost
    {
        [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);
        [DllImport("user32.dll")] static extern bool EnableWindow(IntPtr hWnd, bool bEnable);
        [DllImport("user32.dll")] static extern bool IsWindowEnabled(IntPtr hWnd);
        [DllImport("user32.dll")] static extern IntPtr SetFocus(IntPtr hWnd);
        [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);
        delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
        const uint GW_CHILD = 5, SWP_NOREDRAW = 0x0008, PW_RENDERFULLCONTENT = 2;

        bool desiredInputEnabled;
        IntPtr darkBrush;

        // MsRdpClient10NotSafeForScripting: modern Windows 10/11 ActiveX client control.
        public RdpBox() : base("A0C63C30-F08D-4AB4-907C-34905D770C7D") { darkBrush = Win32.CreateSolidBrush(11 | (14 << 8) | (20 << 16)); }
        public object Ocx => GetOcx();
        public bool NativeInputEnabled => IsHandleCreated && IsWindowEnabled(Handle);

        // mstscax.dll's ATL host class uses COLOR_WINDOW (pure white) and paints white in WM_PAINT before
        // UIMainClass/OPWindowClass covers it. Painting the container dark #0b0e14 eliminates white flashes.
        protected override void WndProc(ref Message m)
        {
            if (darkBrush != IntPtr.Zero && IsHandleCreated) {
                if (m.Msg == Win32.WM_ERASEBKGND || m.Msg == Win32.WM_PRINTCLIENT) {
                    if (Win32.GetClientRect(Handle, out Win32.RECT rc)) Win32.FillRect(m.WParam, ref rc, darkBrush);
                    m.Result = new IntPtr(m.Msg == Win32.WM_ERASEBKGND ? 1 : 0);
                    return;
                }
                if (m.Msg == Win32.WM_PAINT) {
                    IntPtr hdc = Win32.BeginPaint(Handle, out Win32.PAINTSTRUCT ps);
                    if (hdc != IntPtr.Zero) { Win32.FillRect(hdc, ref ps.PaintRect, darkBrush); Win32.EndPaint(Handle, ref ps); }
                    m.Result = IntPtr.Zero;
                    return;
                }
            }
            base.WndProc(ref m);
        }

        public object EnsureOcx()
        {
            for (Control parent = Parent; parent != null; parent = parent.Parent) GC.KeepAlive(parent.Handle);
            Rectangle target = Bounds;
            if (!IsHandleCreated) CreateHandle();
            object instance = GetOcx() ?? throw new InvalidOperationException("Windows did not create the Remote Desktop ActiveX control.");
            Win32.SetClassLongPtr(Handle, Win32.GCLP_HBRBACKGROUND, Win32.GetStockObject(Win32.BLACK_BRUSH));
            if (target.Width > 0 && target.Height > 0) SyncHostBounds(target);
            SetInputEnabled(desiredInputEnabled);
            return instance;
        }

        IntPtr FindChildWindow(Func<IntPtr, string, bool> predicate)
        {
            if (!IsHandleCreated) return IntPtr.Zero;
            IntPtr match = IntPtr.Zero;
            EnumChildWindows(Handle, (h, lp) => {
                if (!predicate(h, Win32.GetClassName(h))) return true;
                match = h;
                return false;
            }, IntPtr.Zero);
            return match;
        }

        public bool HasOutputSurface() => FindChildWindow((h, cls) =>
            (cls == "OPWindowClass" || cls == "UIMainClass") && (Win32.GetWindowLongPtr(h, Win32.GWL_STYLE).ToInt64() & Win32.WS_VISIBLE) != 0) != IntPtr.Zero;

        void PositionHostAndChild(int x, int y, int width, int height, uint flags)
        {
            Win32.SetWindowPos(Handle, IntPtr.Zero, x, y, width, height, flags);
            IntPtr child = GetWindow(Handle, GW_CHILD);
            if (child != IntPtr.Zero) Win32.SetWindowPos(child, IntPtr.Zero, 0, 0, width, height, flags);
        }

        // Re-apply the fitted viewport to both AxHost wrapper and inner ATL ActiveX child HWND so reveal fills stage.
        public void SyncHostBounds(Rectangle target)
        {
            if (target.Width <= 0 || target.Height <= 0) return;
            if (Bounds != target) Bounds = target;
            if (IsHandleCreated) PositionHostAndChild(target.X, target.Y, target.Width, target.Height, Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE);
        }

        // Nudge 1px with SWP_NOREDRAW and restore synchronously so mstscax rescales SmartSizing/EnableZoom immediately.
        public void RefreshSmartSizing()
        {
            if (!IsHandleCreated) return;
            Rectangle target = Bounds;
            if (target.Width < 4 || target.Height < 4) return;
            PositionHostAndChild(target.X, target.Y, target.Width - 1, target.Height, Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE | SWP_NOREDRAW);
            PositionHostAndChild(target.X, target.Y, target.Width, target.Height, Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE);
        }

        // Enforce native Win32 EnableWindow so View-Only blocks 100% of input from reaching IHWindowClass.
        public void SetInputEnabled(bool allow)
        {
            desiredInputEnabled = allow;
            if (Enabled != allow) Enabled = allow;
            if (IsHandleCreated) EnableWindow(Handle, allow);
        }

        // Focus inner IHWindowClass HWND directly so keyboard takeover engages immediately without an extra click.
        public void FocusInput()
        {
            if (!IsHandleCreated || !Visible) return;
            Focus();
            IntPtr target = FindInputHwnd();
            if (target != IntPtr.Zero) SetFocus(target);
        }

        internal IntPtr FindInputHwnd()
        {
            if (!IsHandleCreated) return IntPtr.Zero;
            IntPtr uiMain = IntPtr.Zero;
            IntPtr ih = FindChildWindow((h, cls) => {
                if (cls == "IHWindowClass") return true;
                if (cls == "UIMainClass" && uiMain == IntPtr.Zero) uiMain = h;
                return false;
            });
            return ih != IntPtr.Zero ? ih : (uiMain != IntPtr.Zero ? uiMain : Handle);
        }

        // The temporary focus sample never goes to StateStore. Persist only the tiny blurred PNG.
        internal static Bitmap SoftenFocusFrame(Bitmap raw) =>
            SoftenFrame(raw, Math.Min(320, raw.Width / 5), Math.Min(180, raw.Height / 5), 2, true);

        internal static byte[] EncodeBackdrop(Bitmap raw)
        {
            using (Bitmap tiny = SoftenFrame(raw, 96, 54, 4, false)) {
                if (tiny == null) return null;
                using (var ms = new MemoryStream()) { tiny.Save(ms, ImageFormat.Png); return ms.ToArray(); }
            }
        }

        internal Bitmap CaptureViewerFrame()
        {
            if (!IsHandleCreated || !Visible || Width < 64 || Height < 36) return null;
            Bitmap raw = null;
            try {
                raw = new Bitmap(Width, Height, PixelFormat.Format32bppRgb);
                using (var g = Graphics.FromImage(raw)) {
                    IntPtr hdc = g.GetHdc();
                    try { if (Win32.PrintWindow(Handle, hdc, PW_RENDERFULLCONTENT)) return raw; }
                    finally { g.ReleaseHdc(hdc); }
                }
            } catch (Exception ex) when (ex is ExternalException || ex is ArgumentException || ex is InvalidOperationException) {
                // The ActiveX surface may be replaced during a display change.
            }
            raw?.Dispose();
            return null;
        }

        static Bitmap SoftenFrame(Bitmap raw, int width, int height, int radius, bool skipBlank)
        {
            Bitmap sample = null;
            try {
                sample = new Bitmap(width, height, PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(sample)) {
                    // Focus frames get three blur passes below. Preserve the area filter
                    // for the much smaller persisted backdrop.
                    g.InterpolationMode = skipBlank ? InterpolationMode.Bilinear : InterpolationMode.HighQualityBilinear;
                    g.DrawImage(raw, 0, 0, width, height);
                }
                if (FrameBlur.BlurNonBlackInPlace(sample, radius, 3, skipBlank)) return sample;
            } catch (Exception ex) when (ex is ExternalException || ex is ArgumentException || ex is InvalidOperationException) { }
            sample?.Dispose();
            return null;
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (darkBrush != IntPtr.Zero) { Win32.DeleteObject(darkBrush); darkBrush = IntPtr.Zero; }
        }
    }

    static class Program
    {
        [DllImport("user32.dll")] static extern void DisableProcessWindowsGhosting();
        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool LogonUser(string user, string domain, string password, int logonType, int provider, out IntPtr token);

        internal static string baseDir = AppDomain.CurrentDomain.BaseDirectory;

        internal static Icon LoadAppIcon()
        {
            try { using (var stream = typeof(Program).Assembly.GetManifestResourceStream("Annex.app.ico")) if (stream != null) return new Icon(stream); } catch { }
            try { return Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
            return null;
        }

        internal static Icon LoadSmallIcon(Icon source)
        {
            if (source == null) return null;
            try { return new Icon(source, SystemInformation.SmallIconSize); } catch { return null; }
        }

        internal static bool HasSavedPassword() => StateStore.HasCredential(baseDir);

        internal static string LoadPassword()
        {
            try {
                byte[] protectedBytes = StateStore.GetCredential(baseDir);
                if (protectedBytes != null && protectedBytes.Length > 0)
                    return Encoding.UTF8.GetString(ProtectedData.Unprotect(protectedBytes, null, DataProtectionScope.CurrentUser));
            } catch (Exception ex) { AppLog.Write("cred load failed: " + ex.Message); }
            return null;
        }

        internal static bool SavePassword(string pw)
        {
            try { StateStore.SetCredential(baseDir, ProtectedData.Protect(Encoding.UTF8.GetBytes(pw), null, DataProtectionScope.CurrentUser)); return true; }
            catch (Exception ex) { AppLog.Write("cred save failed: " + ex.Message); return false; }
        }

        internal static bool ClearPassword()
        {
            try { StateStore.ClearCredential(baseDir); return true; }
            catch (Exception ex) { AppLog.Write("cred delete failed: " + ex.Message); return false; }
        }

        internal static string DetachEventName(string root)
        {
            string normalized = Path.GetFullPath(root).TrimEnd('\\', '/').ToUpperInvariant();
            return "Local\\Annex.Detach." + Win32.CurrentUserSid.Value + "." + Win32.Sha256Hex(normalized).Substring(0, 20);
        }

        internal static int SignalDetach(string root)
        {
            try {
                using (var signal = EventWaitHandle.OpenExisting(DetachEventName(root))) {
                    signal.Set();
                    return 0;
                }
            } catch (WaitHandleCannotBeOpenedException) { return 1; }
            catch (Exception ex) { AppLog.Write("detach signal failed: " + ex.Message); return 1; }
        }

        internal static uint GetChildSessionId() => Win32.WTSGetChildSessionId(out uint sessionId) ? sessionId : throw new Win32Exception(Marshal.GetLastWin32Error());

        internal static void LogoffChildSession(uint sessionId)
        {
            if (!Win32.WTSLogoffSession(IntPtr.Zero, sessionId, false)) throw new Win32Exception(Marshal.GetLastWin32Error());
            AppLog.Write("signout requested for child session " + sessionId);
        }

        internal static uint[] FindUserChildSessions()
        {
            var found = new List<uint>();
            if (!Win32.WTSEnumerateSessions(IntPtr.Zero, 0, 1, out IntPtr sessions, out int count)) return found.ToArray();
            try {
                uint current = (uint)NativeProcess.CurrentSession(), console = Win32.WTSGetActiveConsoleSessionId();
                int stride = Marshal.SizeOf<Win32.WTS_SESSION_INFO>();
                for (int i = 0; i < count; i++) {
                    var info = Marshal.PtrToStructure<Win32.WTS_SESSION_INFO>(IntPtr.Add(sessions, i * stride));
                    if (!PeerIdentity.IsTarget(info.SessionId, current, console)) continue;
                    if (!Win32.WTSQuerySessionInformation(IntPtr.Zero, info.SessionId, 5 /* WTSUserName */, out IntPtr buffer, out uint _)) continue;
                    try { if (string.Equals(Marshal.PtrToStringUni(buffer), Environment.UserName, StringComparison.OrdinalIgnoreCase)) found.Add(info.SessionId); }
                    finally { Win32.WTSFreeMemory(buffer); }
                }
            } finally { Win32.WTSFreeMemory(sessions); }
            return found.ToArray();
        }

        internal static int LogoffAllUserChildSessions(bool wait)
        {
            var targets = new HashSet<uint>(FindUserChildSessions());
            if (Win32.WTSGetChildSessionId(out uint reported) && PeerIdentity.IsTarget(reported, (uint)NativeProcess.CurrentSession(), Win32.WTSGetActiveConsoleSessionId()))
                targets.Add(reported);
            int signedOut = 0;
            foreach (uint target in targets) {
                if (Win32.WTSLogoffSession(IntPtr.Zero, target, wait)) {
                    signedOut++;
                    AppLog.Write("signout requested for child session " + target + " (wait=" + wait + ")");
                } else {
                    int err = Marshal.GetLastWin32Error();
                    if (err != 2 && err != 1168 && err != 7022) AppLog.Write("signout failed for child session " + target + ": error " + err);
                }
            }
            return signedOut;
        }

        // Windows' own check of the typed password so a typo is caught before connecting (only definite wrong password counts).
        internal static bool PasswordRejected(string password)
        {
            if (LogonUser(Environment.UserName, Environment.MachineName, password, 3 /* network */, 0, out IntPtr token)) { Win32.CloseHandle(token); return false; }
            int error = Marshal.GetLastWin32Error();
            AppLog.Write("password check: error " + error);
            return error == 1326;
        }

        internal static string PromptPassword(IWin32Window owner, string account)
        {
            using (var d = PasswordForm(account, out TextBox tb, PasswordRejected, SignInAccount.Current())) {
                if (owner != null) d.StartPosition = FormStartPosition.CenterParent;
                return (owner != null ? d.ShowDialog(owner) : d.ShowDialog()) == DialogResult.OK ? tb.Text : null;
            }
        }

        internal static Form PasswordForm(string account, out TextBox tb, Func<string, bool> rejected = null, SignInAccount info = null)
        {
            info = info ?? new SignInAccount(false, null, false);
            var bodyFont = Theme.DialogBody(Theme.Scale(null));
            var titleFont = Theme.DialogTitle(Theme.Scale(null));
            Form d = Theme.CreateDialog("Annex - one-time setup", bodyFont, titleFont);
            d.StartPosition = FormStartPosition.CenterScreen;
            d.ShowInTaskbar = true;
            float s = Theme.Scale(d);

            int padX = Theme.Px(Theme.DialogInset, s), padTop = padX, markSize = Theme.Px(32, s);
            int colLeft = padX + markSize + Theme.Px(14, s), colWidth = Theme.Px(374, s), contentRight = colLeft + colWidth;

            var mark = new LogoMark { Left = padX, Top = padTop, Size = new Size(markSize, markSize) };
            var title = new Label { Text = "Sign in to the Annex desktop", Left = colLeft, Top = padTop, AutoSize = true, MaximumSize = new Size(colWidth, 0), Font = titleFont, ForeColor = Theme.Text, UseMnemonic = false };
            var lbl = new Label { Text = info.PasswordHint(account) + " Stored DPAPI-encrypted for this user only.", Left = colLeft, AutoSize = true, MaximumSize = new Size(colWidth, 0), ForeColor = Theme.Muted, UseMnemonic = false };
            tb = new TextBox { UseSystemPasswordChar = true, AccessibleName = info.MicrosoftAccount ? "Microsoft account password" : "Windows password" };
            TextBox box = tb;
            var field = new FieldBox(tb) { Left = colLeft, Width = colWidth };
            int errorHeight = Math.Max(Theme.Px(34, s), TextRenderer.MeasureText("Ag" + Environment.NewLine + "Ag", bodyFont).Height + Theme.Px(2, s));
            var error = new Label { Left = colLeft, Width = colWidth, Height = errorHeight, ForeColor = Theme.Bad, UseMnemonic = false };

            d.Controls.AddRange(new Control[] { mark, title, lbl, field, error });
            lbl.Top = title.Top + title.PreferredSize.Height + Theme.Px(6, s);
            field.Top = Math.Max(mark.Bottom, lbl.Top + lbl.PreferredSize.Height) + Theme.Px(14, s);
            error.Top = field.Bottom + Theme.Px(8, s);

            int contentBottom = error.Bottom;
            if (info.PasswordlessOnly) {
                const string link = "Turn it off in Sign-in options";
                var hello = new LinkLabel {
                    Text = "Windows allows only Windows Hello sign-in for Microsoft accounts on this PC, which blocks passwords. " + link + ".",
                    Left = colLeft, Top = contentBottom + Theme.Px(10, s), AutoSize = true, MaximumSize = new Size(colWidth, 0),
                    ForeColor = Theme.Muted, LinkColor = Theme.Accent, ActiveLinkColor = Theme.Accent, VisitedLinkColor = Theme.Accent, UseMnemonic = false
                };
                hello.LinkArea = new LinkArea(hello.Text.IndexOf(link, StringComparison.Ordinal), link.Length);
                hello.LinkClicked += delegate { SignInAccount.OpenSignInOptions(); };
                d.Controls.Add(hello);
                int helloH = hello.PreferredSize.Height;
                hello.AutoSize = false; hello.Size = new Size(colWidth, helloH);
                contentBottom = hello.Bottom;
            }

            var cancel = AnnexDialog.MakeButton("Cancel", ButtonKind.Secondary, DialogResult.Cancel, s);
            var ok = AnnexDialog.MakeButton("Save", ButtonKind.Primary, DialogResult.None, s);
            string refused = null; bool blankConfirmed = false;
            ok.Click += delegate {
                if (box.Text.Length == 0 && !blankConfirmed) { blankConfirmed = true; error.Text = "No password? Press Save again to sign in without one."; return; }
                if (rejected != null && box.Text.Length > 0 && box.Text != refused && rejected(box.Text)) {
                    refused = box.Text; error.Text = "Windows rejected that password. Fix it, or press Save again to try it."; box.Focus(); return;
                }
                d.DialogResult = DialogResult.OK;
            };
            box.TextChanged += delegate { blankConfirmed = false; if (box.Text != refused) error.Text = ""; };
            AnnexDialog.LayoutButtonRow(d, contentRight, contentBottom, cancel, ok);
            d.AcceptButton = ok; d.CancelButton = cancel; d.Shown += delegate { box.Focus(); };
            return d;
        }

        static int Configure(bool interactive)
        {
            var checks = new Troubleshooting(baseDir, new AgentClient(baseDir));
            var helper = checks.Inspect(Check.Startup, 0);
            bool registered = InstallationIdentity.SameRoot(baseDir, InstallationIdentity.Load());
            bool configure = !interactive || !registered || !(checks.Inspect(Check.Sessions, 0) is Finding.Ready);
            if (!configure && !(helper is Finding.Change)) return 0;
            if (interactive) {
                string message = configure
                    ? "Enable Windows child sessions and Remote Desktop, and configure graphics for Annex. Your firewall rules stay unchanged."
                    : "Windows is ready for Annex.";
                if (helper is Finding.Change)
                    message += "\n\nStart this folder’s Annex helper at sign-in.";
                else if (!(helper is Finding.Ready))
                    message += "\n\nCheck Helper at sign-in in Troubleshoot before using apps.";
                if (!AnnexDialog.Ask(null, "Set up Annex?", message + "\n\n" + baseDir, "Set up", "Later", false)) return 0;
            }
            try {
                if (configure && DesktopSetup.Run(baseDir, null) != 0) return 1;
                if (helper is Finding.Change change) checks.Apply(change);
                else if (!interactive && !(helper is Finding.Ready)) throw new IOException("Check Helper at sign-in in Troubleshoot. " + helper.Status);
                return 0;
            } catch (Exception ex) { AnnexDialog.Tell(null, "Setup incomplete", ex.Message, true); return 1; }
        }

        [STAThread]
        internal static int Main(string[] args)
        {
            string command = args.Length == 0 ? "" : args[0].ToLowerInvariant();
            if (command == "-repair") return Troubleshooting.Elevated(baseDir, args);
            if (command == "-setup") return args.Length == 1 ? Configure(false) : DesktopSetup.Run(baseDir, args[1]);
            if (command == "-agent") return SessionAgent.Run(baseDir);
            if (command == "-brave-taskbar") {
                try {
                    if (args.Length != 2) throw new ArgumentException("Expected the path to Brave.", nameof(args));
                    AppLaunchSpec spec = AppLauncher.BraveTaskbar(AppCatalog.Register(args[1]),
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), NativeProcess.IsCurrentSessionChild());
                    using (Process.Start(new ProcessStartInfo(spec.Executable, NativeArguments.Join(spec.Arguments)) {
                        WorkingDirectory = spec.WorkingDirectory, UseShellExecute = false
                    })) return 0;
                } catch (Exception ex) {
                    MessageBox.Show("Could not open Brave. " + ex.Message, "Annex", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return 1;
                }
            }
            if (command == "-exec" || command == "exec") {
                string[] tail = new string[args.Length - 1];
                Array.Copy(args, 1, tail, 0, tail.Length);
                return ExecClient.Run(baseDir, Application.ExecutablePath, tail);
            }
            if (command == "-h" || command == "--help" || command == "-help") { Console.Write(ExecArgs.UsageText); return 0; }
            if (command == "-resetpass") return ClearPassword() ? 0 : 1;
            if (command == "-detach") return SignalDetach(baseDir);

            // Keep Windows from swapping in a white "Not Responding" ghost window while RDP connects on the UI thread.
            DisableProcessWindowsGhosting();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            bool reporting = false;
            Application.ThreadException += (s, e) => {
                AppLog.Write("unexpected error: " + e.Exception);
                if (reporting) return;
                reporting = true;
                try { AnnexDialog.Tell(null, "Something went wrong", e.Exception.Message + " Annex keeps running; details are in launcher.log.", true); }
                catch { } finally { reporting = false; }
            };
            try {
                if (command == "--finish-uninstall") {
                    try { return Removal.FinishAfterExit(args); }
                    catch (Exception ex) { AnnexDialog.Tell(null, "Uninstall incomplete", ex.Message, true); return 1; }
                }
                if (command == "-restore-windows" && args.Length == 2) {
                    return DesktopSetup.Run(baseDir, args[1], true);
                }
                using (var singleton = new Mutex(false, "Local\\Annex.Launcher." + Win32.CurrentUserSid.Value, out bool created)) {
                    if (!created) {
                        MessageBox.Show(command == "--uninstall" ? "Use Uninstall Annex in the tray menu, or exit Annex and try again."
                            : "Annex is already running in this Windows session. Open it from its tray icon.", "Annex");
                        return 1;
                    }
                    if (command == "--uninstall") return Uninstall.Run(baseDir, Uninstall.Confirm(null, baseDir));
                    if (command.Length != 0) { AppLog.Write("Unknown command: " + command); return 2; }
                    if (File.Exists(StateStore.FilePath(baseDir))) {
                        try { StateStore.ReadRequired(baseDir); }
                        catch (Exception ex) {
                            AnnexDialog.Tell(null, "Cannot read annex.state", ex.Message + " Recover a valid copy from this installation before continuing.", true);
                            return 1;
                        }
                    }
                    Configure(true);
                    Removal removal;
                    using (var app = new LauncherApplication(baseDir)) {
                        int result = app.Run();
                        removal = app.PendingRemoval;
                        if (removal == null) return result;
                    }
                    return Uninstall.Run(baseDir, removal);
                }
            } catch (Exception ex) { AppLog.Write("startup failed: " + ex); MessageBox.Show("Annex could not open.\n" + ex.Message, "Annex", MessageBoxButtons.OK, MessageBoxIcon.Error); return 1; }
        }
    }

    // What kind of Windows account signs in to the Annex desktop, so sign-in help can be specific.
    sealed class SignInAccount
    {
        public bool MicrosoftAccount { get; }
        public string Principal { get; }
        public bool PasswordlessOnly { get; }
        public SignInAccount(bool microsoftAccount, string principal, bool passwordlessOnly)
        {
            MicrosoftAccount = microsoftAccount; Principal = string.IsNullOrEmpty(principal) ? null : principal; PasswordlessOnly = passwordlessOnly;
        }

        public string PasswordHint(string account) =>
            !MicrosoftAccount
                ? "Windows password for " + account + ", not your Windows Hello PIN."
                : "Your Microsoft account password" + (Principal != null ? " (" + Principal + ")" : "") + ", not your Windows Hello PIN.";

        public string FailureHelp(string account, int reason)
        {
            if (reason == SignInFailure.AccountLockedOut) return "Windows locked this account after too many wrong passwords. Wait until the lockout ends (usually 10 minutes), then choose Start.";
            if (reason == SignInFailure.AccountRestricted) return "Windows refused this account for this kind of sign-in. Accounts without a password can't sign in to the Annex desktop: set a password in Settings > Accounts > Sign-in options, then choose Start.";
            if (reason == SignInFailure.PasswordExpired || reason == SignInFailure.MustChangePassword) return "Windows wants a new password for this account. Change it (Ctrl+Alt+Del > Change a password), then choose Start.";
            if (reason == SignInFailure.AccountDisabled || reason == SignInFailure.AccountExpired) return "Windows reports this account as disabled or expired.";
            string text = PasswordHint(account);
            if (PasswordlessOnly) text += " Windows Hello-only sign-in is on for this PC, which blocks passwords: turn off \"only allow Windows Hello sign-in for Microsoft accounts\" in Settings > Accounts > Sign-in options.";
            else if (MicrosoftAccount) text += " If you changed it online or have only used a PIN on this PC, lock the PC and sign in once with the password so Windows learns it.";
            return text + " Choose Start to try again.";
        }

        public static void OpenSignInOptions()
        {
            try { Process.Start(new ProcessStartInfo("ms-settings:signinoptions") { UseShellExecute = true }); }
            catch (Exception ex) { AppLog.Write("open sign-in options: " + ex.Message); }
        }

        [DllImport("netapi32.dll", CharSet = CharSet.Unicode)] static extern int NetUserGetInfo(string server, string user, int level, out IntPtr buffer);
        [DllImport("netapi32.dll")] static extern int NetApiBufferFree(IntPtr buffer);
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct USER_INFO_24 { [MarshalAs(UnmanagedType.Bool)] public bool InternetIdentity; public uint Flags; public string Provider; public string Principal; public IntPtr Sid; }

        public static SignInAccount Current()
        {
            bool microsoft = false, passwordless = false; string principal = null;
            try {
                if (NetUserGetInfo(null, Environment.UserName, 24, out IntPtr buffer) == 0) {
                    try { var info = Marshal.PtrToStructure<USER_INFO_24>(buffer); microsoft = info.InternetIdentity; principal = info.Principal; }
                    finally { NetApiBufferFree(buffer); }
                }
            } catch (Exception ex) { AppLog.Write("account type: " + ex.Message); }
            try {
                object value = Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion\PasswordLess\Device", "DevicePasswordLessBuildVersion", null);
                passwordless = value is int v && v == 2;
            } catch (Exception ex) { AppLog.Write("passwordless setting: " + ex.Message); }
            return new SignInAccount(microsoft, principal, passwordless);
        }
    }

    // RDP disconnect reasons meaning Windows refused the account or password (not a dropped connection).
    static class SignInFailure
    {
        public const int WrongPassword = 2055, UnknownUser = 2567, AccountDisabled = 2823, AccountRestricted = 3079,
            AccountLockedOut = 3335, AccountExpired = 3591, MustChangePassword = 4615, PasswordExpired = 3847;
        public static bool IsSignInFailure(int reason) =>
            reason == WrongPassword || reason == UnknownUser || reason == AccountDisabled || reason == AccountRestricted
            || reason == AccountLockedOut || reason == AccountExpired || reason == MustChangePassword || reason == PasswordExpired;
        public static bool ForgetPassword(int reason) =>
            reason == WrongPassword || reason == UnknownUser || reason == AccountRestricted || reason == PasswordExpired || reason == MustChangePassword;
    }
}
