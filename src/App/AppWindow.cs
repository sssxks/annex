using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Annex.Platform;
using Annex.Core;
using Annex.Hud;

namespace Annex.App
{
    // App picker for the Annex desktop: searchable command-palette list with app icons.
    sealed class AppWindow : Form
    {
        const int WM_DPICHANGED = 0x02E0;
        const string DefaultNote = "Browsers and VS Code use a separate Annex profile; games may share settings.";

        readonly Font bodyFont, titleFont;
        readonly ListBox list;
        readonly Label emptyLabel;
        readonly AnnexButton open, browse, refresh;
        readonly Label detail;
        readonly TextBox search;
        readonly Dictionary<string, Bitmap> icons = new Dictionary<string, Bitmap>(StringComparer.OrdinalIgnoreCase);
        AgentApp[] apps = Array.Empty<AgentApp>();
        int hover = -1;
        bool available = true, appsLoaded, fontsDisposed;
        public event Action<string> LaunchRequested; public event EventHandler BrowseRequested, RefreshRequested;

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr SendMessage(IntPtr hwnd, int msg, IntPtr wParam, string lParam);

        static int S(int px, float scale) { return (int)Math.Round(px * scale); }

        public AppWindow()
        {
            Text = "Open an app in Annex";
            bodyFont = new Font("Segoe UI", 9.5f);
            titleFont = new Font("Segoe UI Semibold", 14f);
            Font = bodyFont;
            AutoScaleMode = AutoScaleMode.None;
            float initScale = Theme.Scale(this);
            ClientSize = new Size(S(600, initScale), S(520, initScale));
            MinimumSize = new Size(S(480, initScale), S(440, initScale));
            StartPosition = FormStartPosition.CenterParent;
            BackColor = Theme.Background;
            ForeColor = Theme.Text;
            Theme.DarkChrome(this);

            var layout = new TableLayoutPanel {
                Dock = DockStyle.Fill,
                Padding = new Padding(S(22, initScale), S(20, initScale), S(22, initScale), S(18, initScale)),
                ColumnCount = 1, RowCount = 5, BackColor = Theme.Background
            };
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            Controls.Add(layout);

            var title = new Label {
                Text = "Open an app", AutoSize = true, Font = titleFont, ForeColor = Theme.Text,
                Margin = new Padding(0, 0, 0, S(12, initScale)), UseMnemonic = false
            };
            layout.Controls.Add(title, 0, 0);

            search = new TextBox { AccessibleName = "Search apps" };
            var searchField = new FieldBox(search) { Dock = DockStyle.Top, Margin = new Padding(0, 0, 0, S(10, initScale)) };
            EventHandler applyCue = delegate { SendMessage(search.Handle, 0x1501, (IntPtr)1, "Search apps"); };
            search.HandleCreated += applyCue;
            if (search.IsHandleCreated) applyCue(search, EventArgs.Empty);
            search.TextChanged += delegate { Filter(); };
            search.PreviewKeyDown += (s, e) => { if (e.KeyCode == Keys.Enter || e.KeyCode == Keys.Escape) e.IsInputKey = true; };
            search.KeyDown += (s, e) => {
                if (e.KeyCode == Keys.Down && list.Items.Count > 0) {
                    list.Focus();
                    list.SelectedIndex = list.SelectedIndex < 0 ? 0 : Math.Min(list.Items.Count - 1, list.SelectedIndex + 1);
                    e.Handled = true;
                } else if (e.KeyCode == Keys.Enter) {
                    if (list.SelectedIndex < 0 && list.Items.Count > 0) list.SelectedIndex = 0;
                    if (available && Selected != null) Launch();
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                } else if (e.KeyCode == Keys.Escape) {
                    if (search.Text.Length > 0) search.Clear();
                    else Close();
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                }
            };
            layout.Controls.Add(searchField, 0, 1);

            var listHost = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Background, Margin = new Padding(0, 0, 0, S(10, initScale)) };
            list = new ListBox {
                Dock = DockStyle.Fill, DrawMode = DrawMode.OwnerDrawFixed, ItemHeight = (int)Math.Round(54 * initScale),
                BorderStyle = BorderStyle.None, BackColor = Theme.Background, ForeColor = Theme.Text,
                IntegralHeight = false, AccessibleName = "Installed apps"
            };
            emptyLabel = new Label {
                Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, ForeColor = Theme.Muted,
                BackColor = Theme.Background, UseMnemonic = false, Visible = false,
                Padding = new Padding(S(24, initScale), 0, S(24, initScale), 0)
            };
            emptyLabel.Click += delegate { if (search.Enabled) search.Focus(); };
            HandleCreated += delegate { list.ItemHeight = (int)Math.Round(54 * Theme.Scale(this)); };
            Theme.DarkScrollbars(list);
            list.DrawItem += DrawApp;
            list.MouseMove += (s, e) => { int index = list.IndexFromPoint(e.Location); if (index != hover) { hover = index; list.Invalidate(); } };
            list.MouseLeave += delegate { hover = -1; list.Invalidate(); };
            list.SelectedIndexChanged += delegate { UpdateOpen(); list.Invalidate(); };
            list.DoubleClick += delegate { Launch(); };
            list.PreviewKeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) e.IsInputKey = true; };
            list.KeyDown += (s, e) => {
                if (e.KeyCode == Keys.Enter) { Launch(); e.Handled = true; e.SuppressKeyPress = true; }
                else if (e.KeyCode == Keys.Up && list.SelectedIndex == 0 && search.Enabled) { search.Focus(); search.SelectionStart = search.TextLength; e.Handled = true; }
            };
            listHost.Controls.Add(list);
            listHost.Controls.Add(emptyLabel);
            layout.Controls.Add(listHost, 0, 2);

            detail = new Label {
                AutoSize = true, Dock = DockStyle.Top, ForeColor = Theme.Faint,
                Margin = new Padding(0, 0, 0, S(12, initScale)), UseMnemonic = false, AccessibleName = "App result",
                Text = DefaultNote
            };
            layout.Controls.Add(detail, 0, 3);
            layout.Resize += delegate { detail.MaximumSize = new Size(Math.Max(S(200, Theme.Scale(this)), layout.ClientSize.Width - layout.Padding.Horizontal), 0); };

            var actions = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = false, Margin = Padding.Empty, BackColor = Theme.Background };
            open = MakeButton("Open", ButtonKind.Primary, initScale, delegate { Launch(); });
            browse = MakeButton("Browse app...", ButtonKind.Secondary, initScale, delegate { if (BrowseRequested != null) BrowseRequested(this, EventArgs.Empty); });
            refresh = MakeButton("Refresh apps", ButtonKind.Ghost, initScale, delegate { if (RefreshRequested != null) RefreshRequested(this, EventArgs.Empty); });
            actions.Controls.Add(open); actions.Controls.Add(browse); actions.Controls.Add(refresh);
            layout.Controls.Add(actions, 0, 4);

            open.Enabled = false;
            AcceptButton = open;
            UpdateEmptyState();
            Shown += delegate { search.Focus(); };
        }

        static AnnexButton MakeButton(string text, ButtonKind kind, float scale, EventHandler click)
        {
            var button = new AnnexButton {
                Text = text, AccessibleName = text, Kind = kind, AutoSize = true,
                MinimumSize = new Size(kind == ButtonKind.Primary ? S(110, scale) : 0, S(36, scale)),
                Margin = new Padding(0, 0, S(8, scale), 0),
                Padding = new Padding(S(14, scale), S(2, scale), S(14, scale), S(2, scale))
            };
            button.Click += click;
            return button;
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.Escape && !search.Focused) {
                if (search.Text.Length > 0) { search.Clear(); if (search.Enabled) search.Focus(); }
                else Close();
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_DPICHANGED) {
                int newDpi = (int)(m.WParam.ToInt64() & 0xFFFF);
                if (newDpi >= 96) {
                    float newScale = newDpi / 96f;
                    MinimumSize = new Size(S(480, newScale), S(440, newScale));
                    if (m.LParam != IntPtr.Zero) {
                        var suggested = Marshal.PtrToStructure<Win32.RECT>(m.LParam);
                        int w = Math.Max(MinimumSize.Width, suggested.Right - suggested.Left);
                        int h = Math.Max(MinimumSize.Height, suggested.Bottom - suggested.Top);
                        Bounds = new Rectangle(suggested.Left, suggested.Top, w, h);
                    }
                    if (list != null) {
                        list.ItemHeight = (int)Math.Round(54 * newScale);
                        list.Invalidate();
                    }
                }
                m.Result = IntPtr.Zero;
                return;
            }
            base.WndProc(ref m);
        }

        AgentApp Selected { get { return list.SelectedItem as AgentApp; } }
        void UpdateOpen() { open.Enabled = available && Selected != null; }
        void Launch() { var app = Selected; if (available && app != null && LaunchRequested != null) LaunchRequested(app.Id); }

        void UpdateEmptyState()
        {
            bool empty = list.Items.Count == 0;
            if (empty) {
                string query = search.Text.Trim();
                if (!available) emptyLabel.Text = "Connect the Annex desktop to view apps.";
                else if (!appsLoaded) emptyLabel.Text = "Loading apps...";
                else if (query.Length > 0) emptyLabel.Text = "No apps match \"" + query + "\"";
                else emptyLabel.Text = "No apps found. Use Browse app... to add one.";
            }
            emptyLabel.Visible = empty;
            list.Visible = !empty;
        }

        static string Compact(string text) { return (text ?? "").Replace(" ", "").Replace("-", ""); }

        internal static bool MatchesQuery(AgentApp app, string query)
        {
            if (app == null) return false;
            if (string.IsNullOrEmpty(query)) return true;
            if (app.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 || app.Path.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
            string compact = Compact(query);
            return compact.Length > 0 && (Compact(app.Name).IndexOf(compact, StringComparison.OrdinalIgnoreCase) >= 0
                || Compact(app.Path).IndexOf(compact, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        void Filter()
        {
            string query = search.Text.Trim();
            string selectedId = Selected != null ? Selected.Id : null;
            hover = -1;
            list.BeginUpdate();
            list.Items.Clear();
            foreach (AgentApp app in apps)
                if (MatchesQuery(app, query)) {
                    list.Items.Add(app);
                    if (app.Id == selectedId) list.SelectedItem = app;
                }
            if (query.Length > 0 && list.SelectedIndex < 0 && list.Items.Count > 0)
                list.SelectedIndex = 0;
            list.EndUpdate();
            UpdateOpen();
            UpdateEmptyState();
        }

        Bitmap IconFor(string path)
        {
            Bitmap bitmap;
            if (icons.TryGetValue(path, out bitmap)) return bitmap;
            try { using (Icon icon = File.Exists(path) ? Icon.ExtractAssociatedIcon(path) : null) bitmap = icon != null ? icon.ToBitmap() : null; }
            catch (Exception) { bitmap = null; }
            icons[path] = bitmap; return bitmap;
        }

        void DrawApp(object sender, DrawItemEventArgs e)
        {
            var g = e.Graphics;
            using (var back = new SolidBrush(Theme.Background)) g.FillRectangle(back, e.Bounds);
            if (e.Index < 0 || e.Index >= list.Items.Count) return;
            var app = (AgentApp)list.Items[e.Index];
            float s = Theme.Scale(this);
            bool selected = (e.State & DrawItemState.Selected) != DrawItemState.None;
            var card = new RectangleF(e.Bounds.X + 0.5f, e.Bounds.Y + 2.5f, e.Bounds.Width - 2f, e.Bounds.Height - 5f);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            if (selected || e.Index == hover)
                using (var path = Theme.Rounded(card, 9 * s)) {
                    using (var fill = new SolidBrush(selected ? Theme.SurfaceHover : Theme.Card)) g.FillPath(fill, path);
                    using (var pen = new Pen(selected ? Theme.Accent : Theme.Border, Math.Max(1f, s))) g.DrawPath(pen, path);
                }
            int iconSize = (int)Math.Round(32 * s), left = e.Bounds.X + (int)Math.Round(12 * s);
            var iconBox = new Rectangle(left, e.Bounds.Y + (e.Bounds.Height - iconSize) / 2, iconSize, iconSize);
            Bitmap bitmap = IconFor(app.Path);
            if (bitmap != null) {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.DrawImage(bitmap, iconBox);
            } else {
                var tileRect = new RectangleF(iconBox.X + 0.5f, iconBox.Y + 0.5f, iconBox.Width - 1f, iconBox.Height - 1f);
                using (var path = Theme.Rounded(tileRect, 7 * s)) {
                    using (var fill = new SolidBrush(Theme.Surface)) g.FillPath(fill, path);
                    using (var pen = new Pen(Theme.Border, Math.Max(1f, s))) g.DrawPath(pen, path);
                }
                float pad = iconBox.Width * 0.22f;
                var glyphBox = new RectangleF(iconBox.X + pad, iconBox.Y + pad, iconBox.Width - pad * 2f, iconBox.Height - pad * 2f);
                HudIcons.Draw(g, HudGlyph.AppWindow, glyphBox, Theme.Muted, false);
            }
            int textLeft = iconBox.Right + (int)Math.Round(12 * s), width = Math.Max(40, e.Bounds.Right - textLeft - (int)Math.Round(12 * s));
            Font rowNameFont = HudFonts.Get("Segoe UI Semibold", 13.5f, FontStyle.Regular, s);
            Font rowPathFont = HudFonts.Get("Segoe UI", 11.5f, FontStyle.Regular, s);
            TextRenderer.DrawText(g, app.Name, rowNameFont, new Rectangle(textLeft, e.Bounds.Y + (int)Math.Round(8 * s), width, (int)Math.Round(21 * s)), Theme.Text, TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.VerticalCenter);
            TextRenderer.DrawText(g, app.Path, rowPathFont, new Rectangle(textLeft, e.Bounds.Y + (int)Math.Round(29 * s), width, (int)Math.Round(17 * s)), Theme.Faint, TextFormatFlags.PathEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.VerticalCenter);
        }

        public void SetAvailable(bool value)
        {
            available = value;
            list.Enabled = browse.Enabled = refresh.Enabled = search.Enabled = value;
            UpdateOpen();
            UpdateEmptyState();
            if (!value) detail.Text = "Connect the Annex desktop before opening an app.";
        }

        public void SetApps(AgentApp[] value, string message)
        {
            appsLoaded = true;
            apps = (value ?? Array.Empty<AgentApp>()).OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
            Filter();
            if (!string.IsNullOrEmpty(message)) detail.Text = message;
            else if (apps.Length == 0) detail.Text = "No apps found. Browse to an installed app or game EXE.";
            else detail.Text = DefaultNote;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) {
                foreach (var bitmap in icons.Values) if (bitmap != null) bitmap.Dispose();
                icons.Clear();
            }
            base.Dispose(disposing);
            if (disposing && !fontsDisposed) {
                fontsDisposed = true;
                bodyFont.Dispose();
                titleFont.Dispose();
            }
        }
    }
}
