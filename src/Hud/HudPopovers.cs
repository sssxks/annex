using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Windows.Forms;
using Annex.Platform;

namespace Annex.Hud
{
    // 282px Centered Streaming Host Popover.
    sealed class StreamPopoverForm : InteractiveHudForm
    {
        readonly HudTip tip;
        readonly Timer copyFlashTimer = new Timer { Interval = 1200 };
        string stateWord = "Disabled", selectedLabel = "No host (Local desktop only)", addressValue = "gaming-pc:48989", actionText = "Start Host";
        Color stateColor = Theme.Faint;
        bool localOnly = true, canCopyAddress, actionEnabled, actionRunning, canOpenWeb, dropdownOpen, copyFlashed;
        int webPort;
        RectangleF selectRect, kvRect, copyRect, actionRect, webRect;

        protected override Padding ShadowPad => new Padding(32, 22, 32, 42);
        protected override HudTip SharedTip => tip;
        public event EventHandler SelectorClicked, AddressMenuClicked, CopyAddressClicked, PrimaryActionClicked, OpenWebClicked;

        public StreamPopoverForm(HudTip sharedTip)
        {
            tip = sharedTip;
            copyFlashTimer.Tick += delegate { copyFlashed = false; copyFlashTimer.Stop(); RepaintLayered(); };
        }

        public bool DropdownOpen { get => dropdownOpen; set { if (dropdownOpen != value) { dropdownOpen = value; RepaintLayered(); } } }

        public void Configure(string statusWord, Color statusColor, string selectedProfileLabel, bool isLocalOnly,
            string clientAddr, bool copyEnabled, string primaryLabel, bool primaryEnabled, bool isRunning, bool webEnabled, int webUiPort)
        {
            stateWord = statusWord; stateColor = statusColor; selectedLabel = selectedProfileLabel; localOnly = isLocalOnly;
            if (addressValue != clientAddr) { copyFlashed = false; copyFlashTimer.Stop(); }
            addressValue = clientAddr; canCopyAddress = copyEnabled; actionText = primaryLabel; actionEnabled = primaryEnabled;
            actionRunning = isRunning; canOpenWeb = webEnabled; webPort = webUiPort;
            RepaintLayered();
        }

        public void FlashCopied() { copyFlashed = true; copyFlashTimer.Stop(); copyFlashTimer.Start(); RepaintLayered(); }
        public Size DesiredSize(float scale) => new Size(Theme.Px(282, scale), Theme.Px(localOnly ? 80 : 150, scale));

        public Rectangle AddressBoundsScreen() => new Rectangle(LogicalToScreen(new PointF(12f, 74f)),
            new Size(Theme.Px(258, OverlayScale), Theme.Px(28, OverlayScale)));

        public Rectangle SelectorBoundsScreen()
        {
            Point tl = LogicalToScreen(new PointF(12f, 36f));
            return new Rectangle(tl.X, tl.Y, Theme.Px(258, OverlayScale), Theme.Px(30, OverlayScale));
        }

        protected override void PaintSurface(Graphics g, SizeF size)
        {
            DrawCard(g, size);
            const float pad = 12f;
            float innerW = size.Width - pad * 2f;
            var headRight = new RectangleF(pad, 11f, innerW - 2f, 18f);
            DrawText("Streaming host", HudFontStyle.Semibold, 12.5f, Theme.Text, new RectangleF(pad + 2f, 11f, innerW * 0.58f, 18f));
            if (actionRunning) {
                float dotX = headRight.Right - HudText.Measure(stateWord, HudFontStyle.Semibold, 11.5f).Width - 12f, dotY = 17f;
                using (var halo = new SolidBrush(Color.FromArgb(60, Theme.Good))) g.FillEllipse(halo, dotX - 2.5f, dotY - 2.5f, 11f, 11f);
                using (var dot = new SolidBrush(Theme.Good)) g.FillEllipse(dot, dotX, dotY, 6f, 6f);
            }
            Color statusInk = !Theme.HighContrast && stateColor.ToArgb() == Theme.Faint.ToArgb() ? Theme.Muted : stateColor;
            DrawText(stateWord, HudFontStyle.Semibold, 11.5f, statusInk, headRight, StringAlignment.Far);

            selectRect = new RectangleF(pad, 36f, innerW, 30f);
            using (var spath = Theme.Rounded(selectRect, 6f)) {
                using (var sfill = new SolidBrush(HoverIndex == 0 || dropdownOpen ? HudPalette.Hover : HudPalette.Elevated)) g.FillPath(sfill, spath);
                using (var spen = new Pen(dropdownOpen ? Color.FromArgb(140, Theme.Accent) : HudPalette.StrongBorder, 1f)) g.DrawPath(spen, spath);
            }
            DrawText(selectedLabel, HudFontStyle.Ui, 12f, Theme.Text, new RectangleF(selectRect.X + 9f, selectRect.Y, selectRect.Width - 28f, selectRect.Height), StringAlignment.Near, true);
            HudIcons.Draw(g, HudGlyph.ChevronDown, new RectangleF(selectRect.Right - 21f, selectRect.Y + 8.5f, 13f, 13f), Theme.Muted, false);

            if (localOnly) { kvRect = copyRect = actionRect = webRect = RectangleF.Empty; return; }

            kvRect = new RectangleF(pad, 74f, innerW, 28f);
            bool copyHot = canCopyAddress && (HoverIndex == 1 || DownIndex == 1);
            using (var kpath = Theme.Rounded(kvRect, 6f)) {
                using (var kfill = new SolidBrush(copyHot && !Theme.HighContrast ? Color.FromArgb(22, 26, 36) : HudPalette.AppBg)) g.FillPath(kfill, kpath);
                if (copyHot) using (var kpen = new Pen(HudPalette.Hairline, 1f)) g.DrawPath(kpen, kpath);
            }
            DrawText(addressValue, HudFontStyle.Mono, 11.5f, canCopyAddress ? Theme.Text : Theme.Faint, new RectangleF(kvRect.X + 9f, kvRect.Y, kvRect.Width - 62f, kvRect.Height), StringAlignment.Near, true);

            HudIcons.Draw(g, HudGlyph.ChevronDown, new RectangleF(kvRect.Right - 46f, kvRect.Y + 8f, 12f, 12f),
                HoverIndex == 4 ? Theme.Accent : Theme.Muted, false);
            copyRect = new RectangleF(kvRect.Right - 26f, kvRect.Y + 2f, 24f, 24f);
            if (copyHot)
                using (var cpath = Theme.Rounded(copyRect, 5f))
                using (var cfill = new SolidBrush(DownIndex == 1 ? HudPalette.IconActive : HudPalette.IconHover)) g.FillPath(cfill, cpath);
            HudIcons.Draw(g, copyFlashed ? HudGlyph.Check : HudGlyph.Copy, RectangleF.Inflate(copyRect, -5.5f, -5.5f), copyFlashed ? Theme.Good : canCopyAddress ? (copyHot ? Theme.Text : Theme.Muted) : Theme.Faint, false);

            const float btnH = 30f, gap = 6f;
            actionRect = new RectangleF(pad, 110f, innerW - btnH - gap, btnH);
            webRect = new RectangleF(actionRect.Right + gap, 110f, btnH, btnH);

            Color abg, aborder = Color.Transparent, actionInk;
            if (!actionEnabled) { abg = HudPalette.Elevated; aborder = HudPalette.StrongBorder; actionInk = Theme.Faint; }
            else if (actionRunning) {
                bool stopHot = HoverIndex == 2 || DownIndex == 2;
                abg = DownIndex == 2 ? (Theme.HighContrast ? SystemColors.Highlight : Color.FromArgb(74, 243, 139, 168))
                    : HoverIndex == 2 ? (Theme.HighContrast ? SystemColors.Highlight : Color.FromArgb(50, 243, 139, 168)) : HudPalette.Elevated;
                aborder = stopHot ? (Theme.HighContrast ? SystemColors.WindowText : Color.FromArgb(115, 243, 139, 168)) : HudPalette.Hairline;
                actionInk = stopHot ? (Theme.HighContrast ? SystemColors.HighlightText : Theme.Bad) : Theme.Text;
            } else {
                abg = DownIndex == 2 ? Theme.AccentHeld : HoverIndex == 2 ? Theme.AccentHover : Theme.Accent;
                actionInk = HudPalette.AppBg;
            }
            using (var apath = Theme.Rounded(actionRect, btnH / 2f)) {
                using (var afill = new SolidBrush(abg)) g.FillPath(afill, apath);
                if (aborder != Color.Transparent) using (var apen = new Pen(aborder, 1f)) g.DrawPath(apen, apath);
            }
            DrawText(actionText, HudFontStyle.Semibold, 12.5f, actionInk, actionRect, StringAlignment.Center);

            Color wbg = DownIndex == 3 && canOpenWeb ? HudPalette.IconActive : HoverIndex == 3 && canOpenWeb ? HudPalette.IconHover : Color.Transparent;
            if (wbg != Color.Transparent) using (var wfill = new SolidBrush(wbg)) g.FillEllipse(wfill, webRect);
            using (var wpen = new Pen(HudPalette.Hairline, 1f)) g.DrawEllipse(wpen, webRect);
            HudIcons.Draw(g, HudGlyph.ExternalLink, RectangleF.Inflate(webRect, -8f, -8f), canOpenWeb ? Theme.Text : Theme.Faint, false);
        }

        protected override int HitTest(PointF pt)
        {
            if (selectRect.Contains(pt)) return 0;
            if (!localOnly) {
                if (kvRect.Contains(pt) && pt.X >= kvRect.Right - 54f && pt.X < kvRect.Right - 26f) return 4;
                if (kvRect.Contains(pt) && canCopyAddress) return 1;
                if (actionRect.Contains(pt) && actionEnabled) return 2;
                if (webRect.Contains(pt) && canOpenWeb) return 3;
            }
            return -1;
        }

        protected override void OnHoverChanged(int p)
        {
            if (p == 1) tip.ShowFor(LogicalToScreen(new PointF(kvRect.X + kvRect.Width / 2f, kvRect.Y)), copyFlashed ? "Copied" : "Copy client address", null, false, false, OverlayScale);
            else if (p == 4) tip.ShowFor(LogicalToScreen(new PointF(kvRect.Right - 40f, kvRect.Y)), "Choose client address", null, false, false, OverlayScale);
            else if (p == 3) tip.ShowFor(LogicalToScreen(new PointF(webRect.Right, webRect.Y)), webPort > 0 ? ("Open Web UI (" + webPort + ")") : "Open Web UI", null, false, true, OverlayScale);
            else tip.HideTip(grace: true);
        }

        protected override void OnItemActivated(int fire)
        {
            RepaintLayered();
            if (fire == 0) SelectorClicked?.Invoke(this, EventArgs.Empty);
            else if (fire == 4) AddressMenuClicked?.Invoke(this, EventArgs.Empty);
            else if (fire == 1) CopyAddressClicked?.Invoke(this, EventArgs.Empty);
            else if (fire == 2) PrimaryActionClicked?.Invoke(this, EventArgs.Empty);
            else if (fire == 3) OpenWebClicked?.Invoke(this, EventArgs.Empty);
        }

        protected override void Dispose(bool disposing) { if (disposing) copyFlashTimer.Dispose(); base.Dispose(disposing); }
    }

    // Shared menu-row visual helpers used by MorePopoverForm, DropdownForm, and AppsPopoverForm.
    static class HudMenuDraw
    {
        public static HudTextCall Row(Graphics g, RectangleF r, HudGlyph glyph, string text, bool enabled, bool danger, bool hov, bool isChecked = false)
        {
            if (hov) Highlight(g, r, danger ? HudPalette.DangerSoft : HudPalette.Hover);
            Color ink = !enabled ? Theme.Faint : danger ? Theme.Bad : Theme.Text;
            float left = r.X + 10f;
            if (glyph == HudGlyph.Check) {
                var box = new RectangleF(left, r.Y + (r.Height - 14f) / 2f, 14f, 14f);
                using (var path = Theme.Rounded(box, 4f)) {
                    if (isChecked) {
                        using (var fill = new SolidBrush(enabled ? Theme.Accent : Theme.Faint)) g.FillPath(fill, path);
                        HudIcons.Draw(g, glyph, box, Theme.OnAccent, true);
                    } else using (var pen = new Pen(enabled ? hov ? Theme.Accent : Theme.Muted : Theme.Faint, 1.2f)) g.DrawPath(pen, path);
                }
            } else if (glyph != HudGlyph.None)
                HudIcons.Draw(g, glyph, new RectangleF(left, r.Y + (r.Height - 14f) / 2f, 14f, 14f), !enabled ? Theme.Faint : danger ? Theme.Bad : hov ? Theme.Accent : Theme.Muted, false);
            left += 22f;
            return new HudTextCall {
                Text = text, Style = danger ? HudFontStyle.Semibold : HudFontStyle.Ui, CssPx = 12.5f, Color = ink,
                LogicalRect = new RectangleF(left, r.Y, r.Right - 10f - left, r.Height),
                VAlign = StringAlignment.Center, Ellipsis = true, Scale = 1f
            };
        }

        public static void Highlight(Graphics g, RectangleF r, Color fill)
        {
            using (var path = Theme.Rounded(r, 7f))
            using (var br = new SolidBrush(fill)) g.FillPath(br, path);
        }

        public static void Separator(Graphics g, float pad, float width, ref float y)
        {
            y += 4f;
            using (var pen = new Pen(HudPalette.Hairline, 1f)) g.DrawLine(pen, pad + 6f, y, width - pad - 6f, y);
            y += 5f;
        }
    }

    // 224px Session Menu Popover.
    sealed class MorePopoverForm : InteractiveHudForm
    {
        readonly Timer resHoverTimer = new Timer { Interval = 150 };
        readonly RectangleF[] rowRects = new RectangleF[3];
        internal string ResolutionName { get; private set; }
        bool resMenuOpen, canEndSession, connected, fullscreen;

        protected override Padding ShadowPad => new Padding(32, 22, 32, 42);
        public event EventHandler ResolutionMenuRequested, TroubleshootClicked, EndSessionClicked, FullscreenClicked;

        public MorePopoverForm()
        {
            resHoverTimer.Tick += delegate { resHoverTimer.Stop(); if (connected && Visible && HoverIndex == 0 && !resMenuOpen) OnItemActivated(0); };
        }

        public bool ResolutionMenuOpen
        {
            get => resMenuOpen;
            set { if (resMenuOpen != value) { resMenuOpen = value; if (value) resHoverTimer.Stop(); RepaintLayered(); } }
        }

        public void Configure(string resolutionName, bool endEnabled, bool attached, bool isFullscreen)
        {
            connected = attached;
            fullscreen = isFullscreen;
            ResolutionName = resolutionName;
            canEndSession = endEnabled;
            if (HoverIndex >= 0 && !IsRowEnabled(HoverIndex)) HoverIndex = -1;
            if (DownIndex >= 0 && !IsRowEnabled(DownIndex)) DownIndex = -1;
            RepaintLayered();
        }

        public Size DesiredSize(float scale) => new Size(Theme.Px(224, scale), Theme.Px(connected || canEndSession ? 123 : 82, scale));

        public Rectangle ResolutionRowBoundsScreen()
        {
            Point tl = LogicalToScreen(new PointF(8f, 8f));
            return new Rectangle(tl.X, tl.Y, Theme.Px(208, OverlayScale), Theme.Px(32, OverlayScale));
        }

        protected override void PaintSurface(Graphics g, SizeF size)
        {
            DrawCard(g, size);
            const float pad = 8f, rowH = 32f, gap = 2f;
            float y = pad, w = size.Width - pad * 2f;
            var first = new RectangleF(pad, y, w, rowH);
            if (connected) DrawRow(g, 0, first, HudGlyph.Monitor, "Resolution", ResolutionName, true, false, true, resMenuOpen);
            else DrawRow(g, 0, first, fullscreen ? HudGlyph.Minimize : HudGlyph.Maximize, fullscreen ? "Exit fullscreen" : "Fullscreen", "F11", true, false, false, false);
            y += rowH + gap;
            DrawRow(g, 1, new RectangleF(pad, y, w, rowH), HudGlyph.Wrench, "Troubleshoot…", null, true, false, false, false); y += rowH;
            if (!connected && !canEndSession) return;
            HudMenuDraw.Separator(g, pad, size.Width, ref y);
            DrawRow(g, 2, new RectangleF(pad, y, w, rowH), HudGlyph.Power, "End session", null, canEndSession, true, false, false);
        }

        void DrawRow(Graphics g, int index, RectangleF r, HudGlyph glyph, string text, string meta, bool enabled, bool danger, bool showChevron, bool active)
        {
            rowRects[index] = r;
            bool hov = enabled && (HoverIndex == index || active);
            var label = HudMenuDraw.Row(g, r, glyph, text, enabled, danger, hov);
            if (!string.IsNullOrEmpty(meta)) {
                float width = Math.Min(label.LogicalRect.Width, (float)Math.Ceiling(HudText.Measure(text, label.Style, label.CssPx).Width) + 2f);
                label.LogicalRect.Width = width;
                float metaLeft = label.LogicalRect.Right + 8f;
                float right = r.Right - (showChevron ? 22f : 10f);
                DrawText(meta, HudFontStyle.Mono, 11f, enabled ? Theme.Muted : Theme.Faint,
                    new RectangleF(metaLeft, r.Y, Math.Max(0f, right - metaLeft), r.Height), StringAlignment.Far, true);
            }
            DrawText(label);
            if (showChevron) HudIcons.Draw(g, HudGlyph.ChevronRight, new RectangleF(r.Right - 18f, r.Y + (r.Height - 11f) / 2f, 11f, 11f), hov ? Theme.Muted : Theme.Faint, false);
        }

        bool IsRowEnabled(int idx) => idx >= 0 && idx < rowRects.Length && (idx != 2 || canEndSession);

        protected override int HitTest(PointF pt)
        {
            for (int i = 0; i < rowRects.Length; i++) if (rowRects[i].Contains(pt) && IsRowEnabled(i)) return i;
            return -1;
        }

        protected override void OnHoverChanged(int idx)
        {
            resHoverTimer.Stop();
            if (connected && idx == 0 && !resMenuOpen) resHoverTimer.Start();
        }

        protected override void OnItemPressed(int idx) => resHoverTimer.Stop();
        protected override void OnOverlayHidden() { resHoverTimer.Stop(); base.OnOverlayHidden(); }

        protected override void OnItemActivated(int fire)
        {
            resHoverTimer.Stop();
            if (fire == 0 && !connected) { FullscreenClicked?.Invoke(this, EventArgs.Empty); return; }
            if (fire == 0) { RepaintLayered(); ResolutionMenuRequested?.Invoke(this, EventArgs.Empty); return; }
            HideOverlay();
            if (fire == 1) TroubleshootClicked?.Invoke(this, EventArgs.Empty);
            else if (fire == 2) EndSessionClicked?.Invoke(this, EventArgs.Empty);
        }

        public bool HandleKey(Keys key)
        {
            if (key == Keys.Down || key == Keys.Up) { resHoverTimer.Stop(); return StepHover(rowRects.Length, IsRowEnabled, key == Keys.Down); }
            if (connected && key == Keys.Right && HoverIndex == 0 && IsRowEnabled(0)) { OnItemActivated(0); return true; }
            if ((key == Keys.Enter || key == Keys.Space) && HoverIndex >= 0 && IsRowEnabled(HoverIndex)) { DownIndex = -1; OnItemActivated(HoverIndex); return true; }
            return false;
        }

        protected override void Dispose(bool disposing) { if (disposing) resHoverTimer.Dispose(); base.Dispose(disposing); }
    }

    sealed class DropdownEntry
    {
        public string Label = "", Meta = "";
        public bool Checked, Enabled = true, SeparatorBefore;
        public Action OnClick;
    }

    // Shared rounded dark-glass floating dropdown for Host selector and Resolution.
    sealed class DropdownForm : InteractiveHudForm
    {
        readonly List<DropdownEntry> entries = new List<DropdownEntry>();
        readonly List<RectangleF> rowRects = new List<RectangleF>();
        float logicalWidth = 220f, logicalHeight = 42f;

        protected override Padding ShadowPad => new Padding(28, 20, 28, 36);
        public bool IsOpen => Visible;
        public int EntryCount => entries.Count;

        public void Open(IList<DropdownEntry> items, Rectangle anchorScreen, bool preferSide, float minLogicalWidth, float scale, bool center = false)
        {
            entries.Clear();
            if (items != null) entries.AddRange(items);
            HoverIndex = DownIndex = -1;
            InvalidateSurface();

            float maxW = minLogicalWidth, h = 12f;
            for (int i = 0; i < entries.Count; i++) {
                DropdownEntry item = entries[i];
                if (i > 0) h += item.SeparatorBefore ? 9f : 2f;
                h += 30f;
                float lw = 54f + HudText.Measure(item.Label, HudFontStyle.Ui, 12f).Width;
                if (!string.IsNullOrEmpty(item.Meta)) lw += 14f + HudText.Measure(item.Meta, HudFontStyle.Mono, 11f).Width;
                if (lw > maxW) maxW = lw;
            }
            logicalWidth = Math.Min(360f, maxW); logicalHeight = Math.Max(42f, h);

            int pw = (int)Math.Ceiling(logicalWidth * scale), ph = (int)Math.Ceiling(logicalHeight * scale);
            Screen scr = Screen.FromPoint(anchorScreen.Location);
            Rectangle work = scr.WorkingArea.Contains(anchorScreen.Location) ? scr.WorkingArea : scr.Bounds;
            int x = preferSide ? anchorScreen.Right + Theme.Px(6, scale) : anchorScreen.Left;
            if (center) x += (anchorScreen.Width - pw) / 2;
            int y = preferSide ? anchorScreen.Top - Theme.Px(6, scale) : anchorScreen.Bottom + Theme.Px(4, scale);
            if (preferSide && x + pw > work.Right - 6) x = anchorScreen.Left - pw - Theme.Px(6, scale);
            if (!preferSide && y + ph > work.Bottom - 6) y = anchorScreen.Top - ph - Theme.Px(4, scale);
            x = Math.Max(work.Left + 6, Math.Min(work.Right - pw - 6, x));
            y = Math.Max(work.Top + 6, Math.Min(work.Bottom - ph - 6, y));
            ShowOverlay(new Rectangle(x, y, pw, ph), 255, scale);
            Win32.BringToFrontNoActivate(Handle);
        }

        protected override void PaintSurface(Graphics g, SizeF size)
        {
            DrawCard(g, size, 10f, 8f, 18f, 150);
            rowRects.Clear();
            const float pad = 6f, rowH = 30f, gap = 2f;
            float y = pad, w = size.Width - pad * 2f;
            for (int i = 0; i < entries.Count; i++) {
                DropdownEntry item = entries[i];
                if (i > 0) { if (item.SeparatorBefore) HudMenuDraw.Separator(g, pad, size.Width, ref y); else y += gap; }
                var r = new RectangleF(pad, y, w, rowH);
                rowRects.Add(r);
                if (item.Enabled && HoverIndex == i) HudMenuDraw.Highlight(g, r, DownIndex == i ? HudPalette.IconActive : HudPalette.Hover);
                if (item.Checked) HudIcons.Draw(g, HudGlyph.Check, new RectangleF(r.X + 9f, r.Y + (r.Height - 13f) / 2f, 13f, 13f), Theme.Accent, false);
                float textLeft = r.X + 28f, metaW = !string.IsNullOrEmpty(item.Meta) ? HudText.Measure(item.Meta, HudFontStyle.Mono, 11f).Width : 0f;
                Color ink = !item.Enabled ? Theme.Faint : item.Checked ? HudPalette.PureWhite : Theme.Text;
                DrawText(item.Label, HudFontStyle.Ui, 12f, ink, new RectangleF(textLeft, r.Y, Math.Max(0f, r.Right - textLeft - (metaW > 0f ? metaW + 20f : 10f)), r.Height), StringAlignment.Near, true);
                if (!string.IsNullOrEmpty(item.Meta)) DrawText(item.Meta, HudFontStyle.Mono, 11f, !item.Enabled ? Theme.Faint : item.Checked ? Theme.Accent : Theme.Muted, new RectangleF(r.X, r.Y, r.Width - 10f, r.Height), StringAlignment.Far);
                y += rowH;
            }
        }

        protected override int HitTest(PointF pt)
        {
            for (int i = 0; i < rowRects.Count && i < entries.Count; i++) if (rowRects[i].Contains(pt) && entries[i].Enabled) return i;
            return -1;
        }

        protected override void OnItemActivated(int fire)
        {
            Action callback = entries[fire].OnClick;
            HideOverlay();
            callback?.Invoke();
        }

        public bool HandleKey(Keys key)
        {
            if (key == Keys.Left) { HideOverlay(); return true; }
            if (key == Keys.Down || key == Keys.Up) return StepHover(entries.Count, i => entries[i].Enabled, key == Keys.Down);
            if ((key == Keys.Enter || key == Keys.Space) && HoverIndex >= 0 && HoverIndex < entries.Count && entries[HoverIndex].Enabled) {
                DownIndex = -1; OnItemActivated(HoverIndex); return true;
            }
            return false;
        }
    }

    sealed class QuickAppEntry { public string Id = "", Name = "", Path = ""; }

    // 248px Quick-Launch "Launch in Annex" Popover.
    sealed class AppsPopoverForm : InteractiveHudForm
    {
        readonly List<QuickAppEntry> apps = new List<QuickAppEntry>();
        readonly List<RectangleF> appRects = new List<RectangleF>();
        readonly Dictionary<string, Bitmap> iconCache = new Dictionary<string, Bitmap>(StringComparer.OrdinalIgnoreCase);
        RectangleF browseRect;
        string emptyMessage = "Loading apps...";
        int totalAppCount;

        protected override Padding ShadowPad => new Padding(32, 22, 32, 42);
        public event Action<string> AppLaunched;
        public event EventHandler BrowseAllClicked;
        public int DisplayedCount => apps.Count;

        public void Configure(QuickAppEntry[] list, string statusMessage)
        {
            apps.Clear(); totalAppCount = 0;
            if (list != null) {
                foreach (QuickAppEntry item in list) {
                    if (item != null && !string.IsNullOrEmpty(item.Name)) {
                        totalAppCount++;
                        if (apps.Count < 6) apps.Add(item);
                    }
                }
            }
            emptyMessage = string.IsNullOrEmpty(statusMessage) ? "No apps discovered yet" : statusMessage;
            HoverIndex = DownIndex = -1;
            RepaintLayered();
        }

        Bitmap GetAppIcon(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            if (iconCache.TryGetValue(path, out Bitmap cached)) return cached;
            if (!File.Exists(path)) return null;
            Bitmap bmp = null;
            try { using (Icon icon = Icon.ExtractAssociatedIcon(path)) bmp = icon?.ToBitmap(); } catch { }
            return iconCache[path] = bmp;
        }

        float EmptyBlockHeight() => Math.Max(32f, Math.Min(96f, HudText.MeasureWrappedHeight(emptyMessage, HudFontStyle.Ui, 12f, 216f) + 10f));

        public Size DesiredSize(float scale)
        {
            float bodyH = apps.Count > 0 ? (apps.Count * 32f + (apps.Count - 1) * 2f) : EmptyBlockHeight();
            return new Size(Theme.Px(248, scale), (int)Math.Round((83f + bodyH) * scale));
        }

        protected override void PaintSurface(Graphics g, SizeF size)
        {
            DrawCard(g, size);
            const float pad = 8f, rowH = 32f, gap = 2f;
            float w = size.Width - pad * 2f, y = 34f;
            DrawText("Launch in Annex", HudFontStyle.Semibold, 12.5f, Theme.Text, new RectangleF(pad + 6f, 10f, w - 12f, 18f));
            appRects.Clear();
            if (apps.Count == 0) {
                float eh = EmptyBlockHeight();
                bool multi = eh > 34f;
                DrawText(emptyMessage, HudFontStyle.Ui, 12f, Theme.Muted, new RectangleF(pad + 8f, multi ? y + 4f : y, w - 16f, multi ? eh - 8f : eh),
                    StringAlignment.Near, false, multi ? StringAlignment.Near : StringAlignment.Center, true);
                y += eh;
            } else {
                for (int i = 0; i < apps.Count; i++) {
                    if (i > 0) y += gap;
                    var r = new RectangleF(pad, y, w, rowH);
                    appRects.Add(r);
                    if (HoverIndex == i) HudMenuDraw.Highlight(g, r, DownIndex == i ? HudPalette.IconActive : HudPalette.Hover);
                    Bitmap appIcon = GetAppIcon(apps[i].Path);
                    if (appIcon != null) {
                        InterpolationMode prev = g.InterpolationMode;
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        try { g.DrawImage(appIcon, new RectangleF(r.X + 9f, r.Y + (r.Height - 16f) / 2f, 16f, 16f)); }
                        finally { g.InterpolationMode = prev; }
                    } else HudIcons.Draw(g, HudGlyph.AppWindow, new RectangleF(r.X + 10f, r.Y + (r.Height - 14f) / 2f, 14f, 14f), HoverIndex == i ? Theme.Accent : Theme.Muted, false);
                    DrawText(apps[i].Name, HudFontStyle.Ui, 12.5f, Theme.Text, new RectangleF(r.X + 33f, r.Y, r.Width - 43f, r.Height), StringAlignment.Near, true);
                    y += rowH;
                }
            }

            HudMenuDraw.Separator(g, pad, size.Width, ref y);
            browseRect = new RectangleF(pad, y, w, rowH);
            if (HoverIndex == apps.Count) HudMenuDraw.Highlight(g, browseRect, DownIndex == apps.Count ? HudPalette.IconActive : HudPalette.Hover);
            HudIcons.Draw(g, HudGlyph.AppGrid, new RectangleF(browseRect.X + 10f, browseRect.Y + (rowH - 15f) / 2f, 15f, 15f), Theme.Accent, false);
            DrawText(totalAppCount > apps.Count ? $"All apps ({totalAppCount})" : "Browse apps", HudFontStyle.Semibold, 12.5f, Theme.Accent, new RectangleF(browseRect.X + 33f, browseRect.Y, browseRect.Width - 55f, browseRect.Height));
            HudIcons.Draw(g, HudGlyph.ChevronRight, new RectangleF(browseRect.Right - 18f, browseRect.Y + (browseRect.Height - 11f) / 2f, 11f, 11f), Theme.Accent, false);
        }

        protected override int HitTest(PointF pt)
        {
            for (int i = 0; i < appRects.Count; i++) if (appRects[i].Contains(pt)) return i;
            return browseRect.Contains(pt) ? apps.Count : -1;
        }

        protected override void OnItemActivated(int fire)
        {
            HideOverlay();
            if (fire == apps.Count) BrowseAllClicked?.Invoke(this, EventArgs.Empty);
            else if (fire >= 0 && fire < apps.Count) AppLaunched?.Invoke(apps[fire].Id);
        }

        public bool HandleKey(Keys key)
        {
            if (key == Keys.Down || key == Keys.Up) return StepHover(apps.Count + 1, _ => true, key == Keys.Down);
            if ((key == Keys.Enter || key == Keys.Space) && HoverIndex >= 0 && HoverIndex <= apps.Count) { DownIndex = -1; OnItemActivated(HoverIndex); return true; }
            return false;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { foreach (Bitmap bmp in iconCache.Values) bmp?.Dispose(); iconCache.Clear(); }
            base.Dispose(disposing);
        }
    }
}
