using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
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

    // IMsTscAxEvents: OnLoginComplete (first ready reveal), OnDisconnected (sign-in failure reason),
    // and OnRemoteDesktopSizeChange (live SmartSizing resync).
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
            this.onDisconnect = handler;
            this.onSizeChange = onSizeChange;
            this.onLoginComplete = onLoginComplete;
        }
        public void OnLoginComplete() { if (onLoginComplete != null) onLoginComplete(); }
        public void OnDisconnected(int reason) { if (onDisconnect != null) onDisconnect(reason); }
        public void OnRemoteDesktopSizeChange(int width, int height) { if (onSizeChange != null) onSizeChange(width, height); }
    }

    public class RdpBox : AxHost
    {
        [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);
        [DllImport("user32.dll")] static extern bool EnableWindow(IntPtr hWnd, bool bEnable);
        [DllImport("user32.dll")] static extern bool IsWindowEnabled(IntPtr hWnd);
        [DllImport("user32.dll")] static extern IntPtr SetFocus(IntPtr hWnd);
        [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);
        delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);
        const uint GW_CHILD = 5;
        const uint SWP_NOZORDER = 0x0004, SWP_NOREDRAW = 0x0008, SWP_NOACTIVATE = 0x0010;
        const uint PW_RENDERFULLCONTENT = 2;

        bool desiredInputEnabled;
        IntPtr darkBrush;

        // MsRdpClient10NotSafeForScripting: modern Windows 10/11 ActiveX client control.
        public RdpBox() : base("A0C63C30-F08D-4AB4-907C-34905D770C7D")
        {
            darkBrush = Win32.CreateSolidBrush(11 | (14 << 8) | (20 << 16));
        }
        public object Ocx { get { return GetOcx(); } }
        public bool NativeInputEnabled { get { return IsHandleCreated && IsWindowEnabled(Handle); } }

        // mstscax.dll's ATL host class uses COLOR_WINDOW (pure white) and paints white in WM_PAINT
        // before UIMainClass/OPWindowClass covers it (or during resize). Because ATL has WS_CLIPCHILDREN,
        // painting the container dark #0b0e14 here never clips live RDP output while eliminating white flashes.
        protected override void WndProc(ref Message m)
        {
            if (darkBrush != IntPtr.Zero && IsHandleCreated) {
                if (m.Msg == Win32.WM_ERASEBKGND) {
                    Win32.RECT rc;
                    if (Win32.GetClientRect(Handle, out rc)) Win32.FillRect(m.WParam, ref rc, darkBrush);
                    m.Result = new IntPtr(1);
                    return;
                }
                if (m.Msg == Win32.WM_PAINT) {
                    Win32.PAINTSTRUCT ps;
                    IntPtr hdc = Win32.BeginPaint(Handle, out ps);
                    if (hdc != IntPtr.Zero) {
                        Win32.FillRect(hdc, ref ps.PaintRect, darkBrush);
                        Win32.EndPaint(Handle, ref ps);
                    }
                    m.Result = IntPtr.Zero;
                    return;
                }
                if (m.Msg == Win32.WM_PRINTCLIENT) {
                    Win32.RECT rc;
                    if (Win32.GetClientRect(Handle, out rc)) Win32.FillRect(m.WParam, ref rc, darkBrush);
                    m.Result = IntPtr.Zero;
                    return;
                }
            }
            base.WndProc(ref m);
        }

        public object EnsureOcx()
        {
            for (Control parent = Parent; parent != null; parent = parent.Parent) { IntPtr ignored = parent.Handle; GC.KeepAlive(ignored); }
            Rectangle target = Parent != null ? Parent.ClientRectangle : Bounds;
            if (!IsHandleCreated) CreateHandle();
            object instance = GetOcx();
            if (instance == null) throw new InvalidOperationException("Windows did not create the Remote Desktop ActiveX control.");
            // Stock BLACK_BRUSH never dangles after disposal and replaces ATL's COLOR_WINDOW white brush.
            Win32.SetClassLongPtr(Handle, Win32.GCLP_HBRBACKGROUND, Win32.GetStockObject(Win32.BLACK_BRUSH));
            if (target.Width > 0 && target.Height > 0) SyncHostBounds(target);
            // AxHost.CreateHandle() creates the native HWND enabled even when Enabled == false was set beforehand.
            SetInputEnabled(desiredInputEnabled);
            return instance;
        }

        public bool HasOutputSurface()
        {
            if (!IsHandleCreated) return false;
            bool found = false;
            EnumChildWindows(Handle, (h, lp) => {
                var sb = new StringBuilder(64);
                GetClassName(h, sb, sb.Capacity);
                string cls = sb.ToString();
                if (cls == "OPWindowClass" || cls == "UIMainClass") {
                    long style = Win32.GetWindowLongPtr(h, Win32.GWL_STYLE).ToInt64();
                    if ((style & Win32.WS_VISIBLE) != 0) { found = true; return false; }
                }
                return true;
            }, IntPtr.Zero);
            return found;
        }

        // AxHost resets itself to the ActiveX default 5080x5080 HIMETRIC square (~288x288 at 150% DPI)
        // when CreateHandle runs while Visible == false. Re-apply the parent's client rectangle to both
        // the WinForms AxHost wrapper and its inner ATL ActiveX child HWND so the viewer fills the stage on reveal.
        public void SyncHostBounds(Rectangle target)
        {
            if (target.Width <= 0 || target.Height <= 0) return;
            if (Bounds != target) Bounds = target;
            if (IsHandleCreated) {
                Win32.SetWindowPos(Handle, IntPtr.Zero, target.X, target.Y, target.Width, target.Height, SWP_NOZORDER | SWP_NOACTIVATE);
                IntPtr child = GetWindow(Handle, GW_CHILD);
                if (child != IntPtr.Zero)
                    Win32.SetWindowPos(child, IntPtr.Zero, 0, 0, target.Width, target.Height, SWP_NOZORDER | SWP_NOACTIVATE);
            }
        }

        // mstscax.dll caches its SmartSizing/EnableZoom projection until the ActiveX host receives a WM_SIZE.
        // Synchronously nudge by 1px with SWP_NOREDRAW and restore in the same UI turn so DWM never presents
        // an intermediate size while mstscax immediately rescales the new guest resolution.
        public void RefreshSmartSizing()
        {
            if (!IsHandleCreated) return;
            Rectangle target = Parent != null ? Parent.ClientRectangle : Bounds;
            if (target.Width < 4 || target.Height < 4) return;
            IntPtr child = GetWindow(Handle, GW_CHILD);
            Win32.SetWindowPos(Handle, IntPtr.Zero, target.X, target.Y, target.Width - 1, target.Height, SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOREDRAW);
            if (child != IntPtr.Zero)
                Win32.SetWindowPos(child, IntPtr.Zero, 0, 0, target.Width - 1, target.Height, SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOREDRAW);
            Win32.SetWindowPos(Handle, IntPtr.Zero, target.X, target.Y, target.Width, target.Height, SWP_NOZORDER | SWP_NOACTIVATE);
            if (child != IntPtr.Zero)
                Win32.SetWindowPos(child, IntPtr.Zero, 0, 0, target.Width, target.Height, SWP_NOZORDER | SWP_NOACTIVATE);
        }

        // Enforce native Win32 EnableWindow directly so View-Only blocks 100% of mouse/keyboard input
        // from reaching IHWindowClass and routes clicks/drags cleanly to StagePanel.
        public void SetInputEnabled(bool allow)
        {
            desiredInputEnabled = allow;
            if (Enabled != allow) Enabled = allow;
            if (IsHandleCreated) EnableWindow(Handle, allow);
        }

        // Focus the inner MsRdpClient IHWindowClass HWND directly (AxHost.Focus only focuses the ATL wrapper)
        // so keyboard takeover (Win, Alt+Tab, typing) engages immediately without an extra click.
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
            IntPtr ih = IntPtr.Zero, uiMain = IntPtr.Zero;
            EnumChildWindows(Handle, (h, lp) => {
                var sb = new StringBuilder(64);
                GetClassName(h, sb, sb.Capacity);
                string cls = sb.ToString();
                if (cls == "IHWindowClass") { ih = h; return false; }
                if (cls == "UIMainClass" && uiMain == IntPtr.Zero) uiMain = h;
                return true;
            }, IntPtr.Zero);
            return ih != IntPtr.Zero ? ih : (uiMain != IntPtr.Zero ? uiMain : Handle);
        }

        // Capture a tiny (96x54), irreversibly multi-pass blurred ambient PNG snapshot of the viewer
        // so returning launches have a warm backdrop without ever storing readable text or PII.
        public byte[] CaptureBlurredBackdrop()
        {
            if (!IsHandleCreated || !Visible || Width < 64 || Height < 36) return null;
            try {
                using (var raw = new Bitmap(Width, Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb)) {
                    using (var g = Graphics.FromImage(raw)) {
                        IntPtr hdc = g.GetHdc();
                        try { if (!Win32.PrintWindow(Handle, hdc, PW_RENDERFULLCONTENT)) return null; }
                        finally { g.ReleaseHdc(hdc); }
                    }
                    const int tw = 96, th = 54;
                    using (var tiny = new Bitmap(tw, th, System.Drawing.Imaging.PixelFormat.Format32bppArgb)) {
                        using (var g = Graphics.FromImage(tiny)) {
                            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;
                            g.DrawImage(raw, 0, 0, tw, th);
                        }
                        // Skip near-black / unrendered frames so we never overwrite a valid backdrop with black.
                        if (IsMostlyBlack(tiny)) return null;
                        BoxBlurInPlace(tiny, 4, 3);
                        using (var ms = new MemoryStream()) {
                            tiny.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
                            return ms.ToArray();
                        }
                    }
                }
            } catch { return null; }
        }

        static bool IsMostlyBlack(Bitmap bmp)
        {
            long sum = 0;
            int samples = 0;
            for (int y = 4; y < bmp.Height - 4; y += 6) {
                for (int x = 4; x < bmp.Width - 4; x += 8) {
                    Color c = bmp.GetPixel(x, y);
                    sum += c.R + c.G + c.B;
                    samples++;
                }
            }
            return samples == 0 || (sum / samples) < 18;
        }

        static void BoxBlurInPlace(Bitmap bmp, int radius, int passes)
        {
            int w = bmp.Width, h = bmp.Height;
            var rect = new Rectangle(0, 0, w, h);
            var data = bmp.LockBits(rect, System.Drawing.Imaging.ImageLockMode.ReadWrite, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            try {
                int stride = data.Stride;
                byte[] src = new byte[stride * h];
                byte[] tmp = new byte[stride * h];
                Marshal.Copy(data.Scan0, src, 0, src.Length);
                for (int p = 0; p < passes; p++) {
                    // Horizontal pass
                    for (int y = 0; y < h; y++) {
                        int row = y * stride;
                        for (int x = 0; x < w; x++) {
                            int b = 0, g = 0, r = 0, cnt = 0;
                            int x0 = Math.Max(0, x - radius), x1 = Math.Min(w - 1, x + radius);
                            for (int k = x0; k <= x1; k++) {
                                int idx = row + k * 4;
                                b += src[idx]; g += src[idx + 1]; r += src[idx + 2]; cnt++;
                            }
                            int dst = row + x * 4;
                            tmp[dst] = (byte)(b / cnt); tmp[dst + 1] = (byte)(g / cnt); tmp[dst + 2] = (byte)(r / cnt); tmp[dst + 3] = 255;
                        }
                    }
                    // Vertical pass
                    for (int y = 0; y < h; y++) {
                        int y0 = Math.Max(0, y - radius), y1 = Math.Min(h - 1, y + radius);
                        for (int x = 0; x < w; x++) {
                            int b = 0, g = 0, r = 0, cnt = 0;
                            for (int k = y0; k <= y1; k++) {
                                int idx = k * stride + x * 4;
                                b += tmp[idx]; g += tmp[idx + 1]; r += tmp[idx + 2]; cnt++;
                            }
                            int dst = y * stride + x * 4;
                            src[dst] = (byte)(b / cnt); src[dst + 1] = (byte)(g / cnt); src[dst + 2] = (byte)(r / cnt); src[dst + 3] = 255;
                        }
                    }
                }
                Marshal.Copy(src, 0, data.Scan0, src.Length);
            } finally {
                bmp.UnlockBits(data);
            }
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (darkBrush != IntPtr.Zero) {
                Win32.DeleteObject(darkBrush);
                darkBrush = IntPtr.Zero;
            }
        }
    }

    internal struct UserChildSession
    {
        public readonly uint SessionId;
        public readonly int State;
        public UserChildSession(uint sessionId, int state) { SessionId = sessionId; State = state; }
    }

    static class Program
    {
        [DllImport("user32.dll")] static extern void DisableProcessWindowsGhosting();

        static string baseDir = AppDomain.CurrentDomain.BaseDirectory;

        internal static Icon LoadAppIcon()
        {
            // Embedded multi-size icon: sharp at every taskbar/tray size and independent of the shell icon cache.
            try {
                using (var stream = typeof(Program).Assembly.GetManifestResourceStream("Annex.app.ico"))
                    if (stream != null) return new Icon(stream);
            } catch { }
            try { return Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
            return null;
        }

        internal static Icon LoadSmallIcon(Icon source)
        {
            if (source == null) return null;
            try { return new Icon(source, SystemInformation.SmallIconSize); }
            catch { return null; }
        }

        internal static bool HasSavedPassword()
        {
            return StateStore.HasCredential(baseDir);
        }

        internal static string LoadPassword()
        {
            try
            {
                byte[] protectedBytes = StateStore.GetCredential(baseDir);
                if (protectedBytes != null && protectedBytes.Length > 0)
                    return Encoding.UTF8.GetString(ProtectedData.Unprotect(protectedBytes, null, DataProtectionScope.CurrentUser));
            }
            catch (Exception ex) { AppLog.Write("cred load failed: " + ex.Message); }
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

        internal static uint GetChildSessionId()
        {
            uint sessionId;
            if (!Win32.WTSGetChildSessionId(out sessionId)) throw new Win32Exception(Marshal.GetLastWin32Error());
            return sessionId;
        }

        internal static void LogoffChildSession(uint sessionId)
        {
            if (!Win32.WTSLogoffSession(IntPtr.Zero, sessionId, false)) throw new Win32Exception(Marshal.GetLastWin32Error());
            AppLog.Write("signout requested for child session " + sessionId);
        }

        internal static UserChildSession[] FindUserChildSessions()
        {
            var found = new System.Collections.Generic.List<UserChildSession>();
            IntPtr sessions; int count;
            if (!Win32.WTSEnumerateSessions(IntPtr.Zero, 0, 1, out sessions, out count)) return found.ToArray();
            try {
                uint current = (uint)NativeProcess.CurrentSession();
                uint console = Win32.WTSGetActiveConsoleSessionId();
                string expectedUser = Environment.UserName;
                int stride = Marshal.SizeOf<Win32.WTS_SESSION_INFO>();
                for (int i = 0; i < count; i++) {
                    var info = Marshal.PtrToStructure<Win32.WTS_SESSION_INFO>(IntPtr.Add(sessions, i * stride));
                    if (!PeerIdentity.IsTarget(info.SessionId, current, console)) continue;
                    IntPtr buffer; uint bytes;
                    if (!Win32.WTSQuerySessionInformation(IntPtr.Zero, info.SessionId, 5 /* WTSUserName */, out buffer, out bytes)) continue;
                    try {
                        string user = Marshal.PtrToStringUni(buffer);
                        if (string.Equals(user, expectedUser, StringComparison.OrdinalIgnoreCase))
                            found.Add(new UserChildSession(info.SessionId, info.State));
                    }
                    finally { Win32.WTSFreeMemory(buffer); }
                }
            }
            finally { Win32.WTSFreeMemory(sessions); }
            return found.ToArray();
        }

        internal static int LogoffAllUserChildSessions(bool wait)
        {
            var targets = new System.Collections.Generic.HashSet<uint>();
            uint current = (uint)NativeProcess.CurrentSession();
            uint console = Win32.WTSGetActiveConsoleSessionId();
            foreach (UserChildSession item in FindUserChildSessions()) targets.Add(item.SessionId);
            uint reported;
            if (Win32.WTSGetChildSessionId(out reported) && PeerIdentity.IsTarget(reported, current, console)) targets.Add(reported);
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

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool LogonUser(string user, string domain, string password, int logonType, int provider, out IntPtr token);

        // Windows' own check of the typed password, so a typo is caught before connecting (and never saved).
        // Only a definite "wrong user name or password" counts; anything else is left to the real sign-in.
        internal static bool PasswordRejected(string password)
        {
            IntPtr token;
            if (LogonUser(Environment.UserName, Environment.MachineName, password, 3 /* network */, 0, out token)) { Win32.CloseHandle(token); return false; }
            int error = Marshal.GetLastWin32Error();
            AppLog.Write("password check: error " + error);
            return error == 1326;
        }

        internal static string PromptPassword(IWin32Window owner, string account)
        {
            TextBox tb;
            using (var d = PasswordForm(account, out tb, PasswordRejected, SignInAccount.Current())) {
                if (owner != null) d.StartPosition = FormStartPosition.CenterParent;
                return (owner != null ? d.ShowDialog(owner) : d.ShowDialog()) == DialogResult.OK ? tb.Text : null;
            }
        }

        static int ScalePx(int px, float scale) { return (int)Math.Round(px * scale); }

        internal static Form PasswordForm(string account, out TextBox tb, Func<string, bool> rejected = null, SignInAccount info = null)
        {
            if (info == null) info = new SignInAccount(false, null, false);
            var bodyFont = new Font("Segoe UI", 9.5f);
            var titleFont = new Font("Segoe UI Semibold", 13f);
            var d = new Form {
                Text = "Annex - one-time setup", FormBorderStyle = FormBorderStyle.FixedDialog,
                StartPosition = FormStartPosition.CenterScreen, MaximizeBox = false, MinimizeBox = false,
                BackColor = Theme.Background, ForeColor = Theme.Text, Font = bodyFont,
                AutoScaleMode = AutoScaleMode.None
            };
            d.Disposed += delegate { bodyFont.Dispose(); titleFont.Dispose(); };
            Theme.DarkChrome(d);
            float s = Theme.Scale(d);

            int padX = ScalePx(22, s);
            int padTop = ScalePx(22, s);
            int padBottom = ScalePx(20, s);
            int markSize = ScalePx(40, s);
            int colLeft = padX + markSize + ScalePx(14, s);
            int colWidth = ScalePx(374, s);
            int contentRight = colLeft + colWidth;

            var mark = new LogoMark { Left = padX, Top = padTop, Size = new Size(markSize, markSize) };
            var title = new Label {
                Text = "Sign in to the Annex desktop", Left = colLeft, Top = padTop,
                AutoSize = true, MaximumSize = new Size(colWidth, 0),
                Font = titleFont, ForeColor = Theme.Text, UseMnemonic = false
            };
            var lbl = new Label {
                Text = info.PasswordHint(account) + " Stored DPAPI-encrypted for this user only.",
                Left = colLeft, AutoSize = true, MaximumSize = new Size(colWidth, 0),
                ForeColor = Theme.Muted, UseMnemonic = false
            };
            tb = new TextBox { UseSystemPasswordChar = true, AccessibleName = info.MicrosoftAccount ? "Microsoft account password" : "Windows password" };
            var box = tb;
            var field = new FieldBox(tb) { Left = colLeft, Width = colWidth };
            int errorHeight = Math.Max(ScalePx(34, s), TextRenderer.MeasureText("Ag" + Environment.NewLine + "Ag", bodyFont).Height + ScalePx(2, s));
            var error = new Label { Left = colLeft, Width = colWidth, Height = errorHeight, ForeColor = Theme.Bad, UseMnemonic = false };

            d.Controls.AddRange(new Control[] { mark, title, lbl, field, error });

            lbl.Top = title.Top + title.PreferredSize.Height + ScalePx(6, s);
            field.Top = Math.Max(mark.Bottom, lbl.Top + lbl.PreferredSize.Height) + ScalePx(14, s);
            error.Top = field.Bottom + ScalePx(8, s);

            int nextTop = error.Bottom + ScalePx(10, s);
            if (info.PasswordlessOnly) {
                // This Windows setting blocks every password sign-in, including the Annex desktop's.
                const string link = "Turn it off in Sign-in options";
                var hello = new LinkLabel {
                    Text = "Windows allows only Windows Hello sign-in for Microsoft accounts on this PC, which blocks passwords. " + link + ".",
                    Left = colLeft, Top = nextTop, AutoSize = true, MaximumSize = new Size(colWidth, 0),
                    ForeColor = Theme.Muted, LinkColor = Theme.Accent, ActiveLinkColor = Theme.Accent,
                    VisitedLinkColor = Theme.Accent, UseMnemonic = false
                };
                hello.LinkArea = new LinkArea(hello.Text.IndexOf(link, StringComparison.Ordinal), link.Length);
                hello.LinkClicked += delegate { SignInAccount.OpenSignInOptions(); };
                d.Controls.Add(hello);
                int helloH = hello.PreferredSize.Height;
                hello.AutoSize = false;
                hello.Size = new Size(colWidth, helloH);
                nextTop = hello.Bottom + ScalePx(14, s);
            }

            int btnW = ScalePx(92, s), btnH = ScalePx(36, s), btnGap = ScalePx(8, s);
            var cancel = new AnnexButton { Text = "Cancel", Kind = ButtonKind.Secondary, Left = contentRight - btnW, Top = nextTop, Size = new Size(btnW, btnH), DialogResult = DialogResult.Cancel };
            var ok = new AnnexButton { Text = "Save", Kind = ButtonKind.Primary, Left = cancel.Left - btnGap - btnW, Top = nextTop, Size = new Size(btnW, btnH) };
            string refused = null; bool blankConfirmed = false;
            ok.Click += delegate {
                // Accounts without a password exist; an empty field needs a second, deliberate Save.
                if (box.Text.Length == 0 && !blankConfirmed) { blankConfirmed = true; error.Text = "No password? Press Save again to sign in without one."; return; }
                // Saving the same text again overrides the check, in case it misjudges an account type.
                if (rejected != null && box.Text.Length > 0 && box.Text != refused && rejected(box.Text)) {
                    refused = box.Text; error.Text = "Windows rejected that password. Fix it, or press Save again to try it."; box.Focus(); return;
                }
                d.DialogResult = DialogResult.OK;
            };
            box.TextChanged += delegate { blankConfirmed = false; if (box.Text != refused) error.Text = ""; };
            d.Controls.Add(ok); d.Controls.Add(cancel);
            d.ClientSize = new Size(contentRight + padX, ok.Bottom + padBottom);
            d.AcceptButton = ok; d.CancelButton = cancel; d.Shown += delegate { box.Focus(); };
            return d;
        }

        [STAThread]
        static int Main(string[] args)
        {
            string command = args.Length == 0 ? "" : args[0].ToLowerInvariant();
            if (command == "-setup") return DesktopSetup.Run(baseDir, args.Length > 1 ? args[1] : null);
            if (command == "-agent") return SessionAgent.Run(baseDir);
            if (command == "-exec" || command == "exec") {
                string[] tail = new string[args.Length - 1];
                Array.Copy(args, 1, tail, 0, tail.Length);
                return ExecClient.Run(baseDir, Application.ExecutablePath, tail);
            }
            if (command == "-h" || command == "--help" || command == "-help") {
                Console.Write(ExecArgs.UsageText);
                return 0;
            }
            if (command == "-resetpass") return ClearPassword() ? 0 : 1;
            if (command == "-enable")
            {
                return Win32.EnableChildSessions() ? 0 : 1;
            }
            if (command == "-check") { bool enabled; return Win32.ChildSessionsEnabled(out enabled) && enabled ? 0 : 1; }
            // The RDP control can block the UI thread for a few seconds while the Annex desktop signs in;
            // without this Windows swaps in a white "Not Responding" ghost window meanwhile.
            DisableProcessWindowsGhosting();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            // Unexpected UI errors: log them and keep running with a short Annex dialog, not the .NET crash box.
            bool reporting = false;
            Application.ThreadException += (s, e) => {
                AppLog.Write("unexpected error: " + e.Exception);
                if (reporting) return;
                reporting = true;
                try { AnnexDialog.Tell(null, "Something went wrong", e.Exception.Message + " Annex keeps running; details are in launcher.log.", true); }
                catch (Exception) { }
                finally { reporting = false; }
            };
            try
            {
                if (command == "-capture-preview" && args.Length == 2) return LauncherPreview.Capture(args[1]);
                if (command == "-capture-screens" && args.Length >= 2) return LauncherPreview.CaptureScreens(args[1], args.Length > 2 ? args[2] : null);
                if (command == "-preview")
                {
                    HostState state = HostState.Stopped;
                    if (args.Length > 1) Enum.TryParse(args[1], true, out state);
                    using (var preview = LauncherPreview.Create(state)) Application.Run(preview);
                    return 0;
                }
                if (command.Length != 0) { AppLog.Write("Unknown command: " + command); return 2; }
                string sid;
                using (var identity = System.Security.Principal.WindowsIdentity.GetCurrent()) sid = identity.User.Value;
                bool created;
                using (var singleton = new System.Threading.Mutex(false, "Local\\Annex.Launcher." + sid, out created))
                {
                    if (!created) { MessageBox.Show("Annex is already running in this Windows session. Open it from its tray icon.", "Annex"); return 0; }
                    using (var app = new LauncherApplication(baseDir)) return app.Run();
                }
            }
            catch (Exception ex) { AppLog.Write("startup failed: " + ex); MessageBox.Show("Annex could not open.\n" + ex.Message, "Annex", MessageBoxButtons.OK, MessageBoxIcon.Error); return 1; }
        }
    }

    // What kind of Windows account signs in to the Annex desktop, so sign-in help can be specific.
    sealed class SignInAccount
    {
        public bool MicrosoftAccount { get; private set; }
        public string Principal { get; private set; }
        public bool PasswordlessOnly { get; private set; }
        public SignInAccount(bool microsoftAccount, string principal, bool passwordlessOnly)
        {
            MicrosoftAccount = microsoftAccount; Principal = string.IsNullOrEmpty(principal) ? null : principal; PasswordlessOnly = passwordlessOnly;
        }

        public string PasswordHint(string account)
        {
            if (!MicrosoftAccount) return "Windows password for " + account + ", not your Windows Hello PIN.";
            return "Your Microsoft account password" + (Principal != null ? " (" + Principal + ")" : "") + ", not your Windows Hello PIN.";
        }

        // Guidance after Windows refused the sign-in (RDP disconnect reason; 0 when unknown).
        public string FailureHelp(string account, int reason)
        {
            if (reason == SignInFailure.AccountLockedOut) return "Windows locked this account after too many wrong passwords. Wait until the lockout ends (usually 10 minutes), then choose Start desktop.";
            if (reason == SignInFailure.AccountRestricted) return "Windows refused this account for this kind of sign-in. Accounts without a password can't sign in to the Annex desktop: set a password in Settings > Accounts > Sign-in options, then choose Start desktop.";
            if (reason == SignInFailure.PasswordExpired || reason == SignInFailure.MustChangePassword) return "Windows wants a new password for this account. Change it (Ctrl+Alt+Del > Change a password), then choose Start desktop.";
            if (reason == SignInFailure.AccountDisabled || reason == SignInFailure.AccountExpired) return "Windows reports this account as disabled or expired.";
            string text = PasswordHint(account);
            if (PasswordlessOnly) text += " Windows Hello-only sign-in is on for this PC, which blocks passwords: turn off \"only allow Windows Hello sign-in for Microsoft accounts\" in Settings > Accounts > Sign-in options.";
            else if (MicrosoftAccount) text += " If you changed it online or have only used a PIN on this PC, lock the PC and sign in once with the password so Windows learns it.";
            return text + " Choose Start desktop to try again.";
        }

        public static void OpenSignInOptions()
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ms-settings:signinoptions") { UseShellExecute = true }); }
            catch (Exception ex) { AppLog.Write("open sign-in options: " + ex.Message); }
        }

        [DllImport("netapi32.dll", CharSet = CharSet.Unicode)] static extern int NetUserGetInfo(string server, string user, int level, out IntPtr buffer);
        [DllImport("netapi32.dll")] static extern int NetApiBufferFree(IntPtr buffer);
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct USER_INFO_24 { [MarshalAs(UnmanagedType.Bool)] public bool InternetIdentity; public uint Flags; public string Provider; public string Principal; public IntPtr Sid; }

        public static SignInAccount Current()
        {
            bool microsoft = false; string principal = null; bool passwordless = false;
            try {
                IntPtr buffer;
                if (NetUserGetInfo(null, Environment.UserName, 24, out buffer) == 0) {
                    try { var info = Marshal.PtrToStructure<USER_INFO_24>(buffer); microsoft = info.InternetIdentity; principal = info.Principal; }
                    finally { NetApiBufferFree(buffer); }
                }
            } catch (Exception ex) { AppLog.Write("account type: " + ex.Message); }
            try {
                object value = Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion\PasswordLess\Device", "DevicePasswordLessBuildVersion", null);
                passwordless = value is int && (int)value == 2;
            } catch (Exception ex) { AppLog.Write("passwordless setting: " + ex.Message); }
            return new SignInAccount(microsoft, principal, passwordless);
        }
    }

    // RDP disconnect reasons meaning Windows refused the account or password (not a dropped connection).
    static class SignInFailure
    {
        public const int WrongPassword = 2055, UnknownUser = 2567, AccountDisabled = 2823, AccountRestricted = 3079,
            AccountLockedOut = 3335, AccountExpired = 3591, MustChangePassword = 4615, PasswordExpired = 3847;
        public static bool IsSignInFailure(int reason)
        {
            switch (reason) {
                case WrongPassword: case UnknownUser: case AccountDisabled: case AccountRestricted:
                case AccountLockedOut: case AccountExpired: case MustChangePassword: case PasswordExpired: return true;
                default: return false;
            }
        }
        // A saved password Windows refused must not be retried: repeated attempts can lock the account.
        public static bool ForgetPassword(int reason) { return reason == WrongPassword || reason == UnknownUser || reason == AccountRestricted || reason == PasswordExpired || reason == MustChangePassword; }
    }
}
