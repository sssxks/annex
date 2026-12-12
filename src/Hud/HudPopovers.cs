using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Windows.Forms;
using Annex.Platform;

namespace Annex.Hud
{
    // 282px Centered Streaming Host Popover matching p2-host.html 1:1.
    sealed class StreamPopoverForm : HudForm
    {
        readonly HudTip tip;
        readonly Timer copyFlashTimer = new Timer { Interval = 1200 };

        string stateWord = "Disabled";
        Color stateColor = Theme.Faint;
        string selectedLabel = "No host (Local desktop only)";
        bool localOnly = true;
        string addressValue = "gaming-pc:48989";
        bool canCopyAddress;
        string actionText = "Start Host";
        bool actionEnabled, actionRunning, canOpenWeb, dropdownOpen;
        int webPort;
        bool copyFlashed;

        RectangleF selectRect, kvRect, copyRect, actionRect, webRect;
        int hoverPart = -1, downPart = -1; // 0=select, 1=copy, 2=action, 3=web

        protected override Padding ShadowPad { get { return new Padding(32, 22, 32, 42); } }

        public event EventHandler SelectorClicked, CopyAddressClicked, PrimaryActionClicked, OpenWebClicked;

        public StreamPopoverForm(HudTip sharedTip)
        {
            tip = sharedTip;
            copyFlashTimer.Tick += delegate { copyFlashed = false; copyFlashTimer.Stop(); RepaintLayered(); };
        }

        public bool DropdownOpen
        {
            get { return dropdownOpen; }
            set { if (dropdownOpen == value) return; dropdownOpen = value; RepaintLayered(); }
        }

        public void Configure(string statusWord, Color statusColor, string selectedProfileLabel, bool isLocalOnly,
            string clientAddr, bool copyEnabled, string primaryLabel, bool primaryEnabled, bool isRunning, bool webEnabled, int webUiPort)
        {
            stateWord = statusWord;
            stateColor = statusColor;
            selectedLabel = selectedProfileLabel;
            localOnly = isLocalOnly;
            addressValue = clientAddr;
            canCopyAddress = copyEnabled;
            actionText = primaryLabel;
            actionEnabled = primaryEnabled;
            actionRunning = isRunning;
            canOpenWeb = webEnabled;
            webPort = webUiPort;
            RepaintLayered();
        }

        public void FlashCopied()
        {
            copyFlashed = true;
            copyFlashTimer.Stop();
            copyFlashTimer.Start();
            RepaintLayered();
        }

        public Size DesiredSize(float scale)
        {
            return new Size((int)Math.Round(282 * scale), (int)Math.Round((localOnly ? 80 : 150) * scale));
        }

        public Rectangle SelectorBoundsScreen()
        {
            Point tl = LogicalToScreen(new PointF(12f, 36f));
            return new Rectangle(tl.X, tl.Y, (int)Math.Round(258f * OverlayScale), (int)Math.Round(30f * OverlayScale));
        }

        protected override void PaintSurface(Graphics g, SizeF size)
        {
            DrawCard(g, size);

            const float pad = 12f;
            float innerW = size.Width - pad * 2f;
            // Row 1: Streaming Host ......... (dot) Running / Disabled
            var headLeft = new RectangleF(pad + 2f, 11f, innerW * 0.58f, 18f);
            var headRight = new RectangleF(pad, 11f, innerW - 2f, 18f);
            DrawText("Streaming host", HudFontStyle.Semibold, 12.5f, Theme.Text, headLeft);
            if (actionRunning) {
                float sw = HudText.Measure(stateWord, HudFontStyle.Semibold, 11.5f).Width;
                float dotX = headRight.Right - sw - 12f;
                float dotY = 11f + (18f - 6f) / 2f;
                using (var halo = new SolidBrush(Color.FromArgb(60, Theme.Good)))
                    g.FillEllipse(halo, dotX - 2.5f, dotY - 2.5f, 11f, 11f);
                using (var dot = new SolidBrush(Theme.Good))
                    g.FillEllipse(dot, dotX, dotY, 6f, 6f);
            }
            Color statusInk = (!Theme.HighContrast && stateColor.ToArgb() == Theme.Faint.ToArgb()) ? Theme.Muted : stateColor;
            DrawText(stateWord, HudFontStyle.Semibold, 11.5f, statusInk, headRight, StringAlignment.Far);

            // Row 2: Custom Styled Profile Selector
            selectRect = new RectangleF(pad, 36f, innerW, 30f);
            using (var spath = Theme.Rounded(selectRect, 6f)) {
                Color sbg = (hoverPart == 0 || dropdownOpen) ? HudPalette.Hover : HudPalette.Elevated;
                using (var sfill = new SolidBrush(sbg)) g.FillPath(sfill, spath);
                using (var spen = new Pen(dropdownOpen ? Color.FromArgb(140, Theme.Accent) : HudPalette.StrongBorder, 1f)) g.DrawPath(spen, spath);
            }
            DrawText(selectedLabel, HudFontStyle.Ui, 12f, Theme.Text, new RectangleF(selectRect.X + 9f, selectRect.Y, selectRect.Width - 28f, selectRect.Height), StringAlignment.Near, true);
            var chev = new RectangleF(selectRect.Right - 21f, selectRect.Y + (selectRect.Height - 13f) / 2f, 13f, 13f);
            HudIcons.Draw(g, HudGlyph.ChevronDown, chev, Theme.Muted, false);

            if (localOnly) {
                kvRect = copyRect = actionRect = webRect = RectangleF.Empty;
                return;
            }

            // Row 3: Monospace Address Box + Copy Icon
            kvRect = new RectangleF(pad, 74f, innerW, 28f);
            bool copyHot = canCopyAddress && (hoverPart == 1 || downPart == 1);
            using (var kpath = Theme.Rounded(kvRect, 6f)) {
                Color kbg = copyHot && !Theme.HighContrast ? Color.FromArgb(22, 26, 36) : HudPalette.AppBg;
                using (var kfill = new SolidBrush(kbg))
                    g.FillPath(kfill, kpath);
                if (copyHot) {
                    using (var kpen = new Pen(HudPalette.Hairline, 1f))
                        g.DrawPath(kpen, kpath);
                }
            }

            DrawText(addressValue, HudFontStyle.Mono, 11.5f, canCopyAddress ? Theme.Text : Theme.Faint, new RectangleF(kvRect.X + 9f, kvRect.Y, kvRect.Width - 36f, kvRect.Height), StringAlignment.Near, true);

            copyRect = new RectangleF(kvRect.Right - 26f, kvRect.Y + 2f, 24f, 24f);
            if (copyHot) {
                using (var cpath = Theme.Rounded(copyRect, 5f))
                using (var cfill = new SolidBrush(downPart == 1 ? HudPalette.IconActive : HudPalette.IconHover))
                    g.FillPath(cfill, cpath);
            }
            Color copyInk = copyFlashed ? Theme.Good : canCopyAddress ? (copyHot ? Theme.Text : Theme.Muted) : Theme.Faint;
            HudIcons.Draw(g, copyFlashed ? HudGlyph.Check : HudGlyph.Copy, RectangleF.Inflate(copyRect, -5.5f, -5.5f), copyInk, false);

            // Row 4: Full-pill Start/Stop Host + 30x30 Circular Open Web UI button
            const float btnH = 30f, gap = 6f;
            actionRect = new RectangleF(pad, 110f, innerW - btnH - gap, btnH);
            webRect = new RectangleF(actionRect.Right + gap, 110f, btnH, btnH);

            Color actionInk;
            using (var apath = Theme.Rounded(actionRect, btnH / 2f)) {
                Color abg;
                Color aborder = Color.Transparent;
                if (!actionEnabled) {
                    abg = HudPalette.Elevated;
                    aborder = HudPalette.StrongBorder;
                    actionInk = Theme.Faint;
                } else if (actionRunning) {
                    bool stopHot = hoverPart == 2 || downPart == 2;
                    abg = downPart == 2 ? (Theme.HighContrast ? SystemColors.Highlight : Color.FromArgb(74, 243, 139, 168))
                        : hoverPart == 2 ? (Theme.HighContrast ? SystemColors.Highlight : Color.FromArgb(50, 243, 139, 168))
                        : HudPalette.Elevated;
                    aborder = stopHot ? (Theme.HighContrast ? SystemColors.WindowText : Color.FromArgb(115, 243, 139, 168)) : HudPalette.Hairline;
                    actionInk = stopHot ? (Theme.HighContrast ? SystemColors.HighlightText : Theme.Bad) : Theme.Text;
                } else {
                    abg = downPart == 2 ? Theme.Accent2
                        : hoverPart == 2 ? Color.FromArgb(158, 196, 255)
                        : Theme.Accent;
                    actionInk = HudPalette.AppBg;
                }
                using (var afill = new SolidBrush(abg)) g.FillPath(afill, apath);
                if (aborder != Color.Transparent)
                    using (var apen = new Pen(aborder, 1f)) g.DrawPath(apen, apath);
            }
            DrawText(actionText, HudFontStyle.Semibold, 12.5f, actionInk, actionRect, StringAlignment.Center);

            Color wbg = downPart == 3 && canOpenWeb ? HudPalette.IconActive : hoverPart == 3 && canOpenWeb ? HudPalette.IconHover : Color.Transparent;
            if (wbg != Color.Transparent) using (var wfill = new SolidBrush(wbg)) g.FillEllipse(wfill, webRect);
            using (var wpen = new Pen(HudPalette.Hairline, 1f)) g.DrawEllipse(wpen, webRect);
            HudIcons.Draw(g, HudGlyph.ExternalLink, RectangleF.Inflate(webRect, -8f, -8f), canOpenWeb ? Theme.Text : Theme.Faint, false);
        }

        int HitPart(PointF pt)
        {
            if (selectRect.Contains(pt)) return 0;
            if (!localOnly) {
                if (kvRect.Contains(pt) && canCopyAddress) return 1;
                if (actionRect.Contains(pt) && actionEnabled) return 2;
                if (webRect.Contains(pt) && canOpenWeb) return 3;
            }
            return -1;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int p = HitPart(PointToLogical(e.Location));
            if (p != hoverPart) {
                hoverPart = p;
                Cursor = p >= 0 ? Cursors.Hand : Cursors.Default;
                RepaintLayered();
                if (p == 1) tip.ShowFor(LogicalToScreen(new PointF(kvRect.X + kvRect.Width / 2f, kvRect.Y)), copyFlashed ? "Copied" : "Copy client address", null, false, false, OverlayScale);
                else if (p == 3) tip.ShowFor(LogicalToScreen(new PointF(webRect.Right, webRect.Y)), webPort > 0 ? ("Open Web UI (" + webPort + ")") : "Open Web UI", null, false, true, OverlayScale);
                else tip.HideTip();
            }
        }

        protected override void OnOverlayHidden()
        {
            if (hoverPart >= 0 || downPart >= 0) {
                hoverPart = downPart = -1;
                Cursor = Cursors.Default;
                InvalidateSurface();
            }
            tip.HideTip();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            hoverPart = downPart = -1;
            tip.HideTip();
            RepaintLayered();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left) { downPart = HitPart(PointToLogical(e.Location)); tip.HideTip(); RepaintLayered(); }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            int hit = HitPart(PointToLogical(e.Location));
            int fire = (e.Button == MouseButtons.Left && downPart >= 0 && hit == downPart) ? hit : -1;
            downPart = -1;
            RepaintLayered();
            if (fire == 0 && SelectorClicked != null) SelectorClicked(this, EventArgs.Empty);
            else if (fire == 1 && CopyAddressClicked != null) CopyAddressClicked(this, EventArgs.Empty);
            else if (fire == 2 && PrimaryActionClicked != null) PrimaryActionClicked(this, EventArgs.Empty);
            else if (fire == 3 && OpenWebClicked != null) OpenWebClicked(this, EventArgs.Empty);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) copyFlashTimer.Dispose();
            base.Dispose(disposing);
        }
    }

    // 224px Session Menu Popover matching #morePopover in ov-interactive.html 1:1.
    // Guest resolution opens the shared rounded DropdownForm beside/below Row 0.
    sealed class MorePopoverForm : HudForm
    {
        readonly Timer resHoverTimer = new Timer { Interval = 150 };
        string resMeta = "1080p";
        bool resMenuOpen;
        bool canReconnect, canEndSession;
        readonly RectangleF[] rowRects = new RectangleF[4];
        int hoverRow = -1, downRow = -1;

        protected override Padding ShadowPad { get { return new Padding(32, 22, 32, 42); } }

        public event EventHandler ResolutionMenuRequested, ResolutionHoverOpened, ReconnectClicked, SetupClicked, EndSessionClicked;

        public MorePopoverForm()
        {
            resHoverTimer.Tick += delegate {
                resHoverTimer.Stop();
                if (Visible && hoverRow == 0 && !resMenuOpen && ResolutionHoverOpened != null)
                    ResolutionHoverOpened(this, EventArgs.Empty);
            };
        }

        public bool ResolutionMenuOpen
        {
            get { return resMenuOpen; }
            set {
                if (resMenuOpen == value) return;
                resMenuOpen = value;
                if (resMenuOpen) resHoverTimer.Stop();
                RepaintLayered();
            }
        }

        public void Configure(int desktopW, int desktopH, bool reconnectEnabled, bool endEnabled)
        {
            if (desktopW == 1280 && desktopH == 720) resMeta = "720p";
            else if (desktopW == 1920 && desktopH == 1080) resMeta = "1080p";
            else if (desktopW == 2560 && desktopH == 1440) resMeta = "1440p";
            else if (desktopW == 3840 && desktopH == 2160) resMeta = "4K";
            else resMeta = desktopW + "\u00D7" + desktopH;
            canReconnect = reconnectEnabled;
            canEndSession = endEnabled;
            if (hoverRow >= 0 && !IsRowEnabled(hoverRow)) hoverRow = -1;
            if (downRow >= 0 && !IsRowEnabled(downRow)) downRow = -1;
            RepaintLayered();
        }

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "Uniform HUD overlay sizing API")]
        public Size DesiredSize(float scale)
        {
            // 8 top + 3 rows*32 + 2 gaps*2 + 9 divider + 1 row*32 + 8 bottom = 157px logical
            return new Size((int)Math.Round(224 * scale), (int)Math.Round(157 * scale));
        }

        public Rectangle ResolutionRowBoundsScreen()
        {
            Point tl = LogicalToScreen(new PointF(8f, 8f));
            return new Rectangle(tl.X, tl.Y, (int)Math.Round(208f * OverlayScale), (int)Math.Round(32f * OverlayScale));
        }

        protected override void PaintSurface(Graphics g, SizeF size)
        {
            DrawCard(g, size);

            const float pad = 8f, rowH = 32f, gap = 2f;
            float y = pad, w = size.Width - pad * 2f;

            DrawMenuRow(g, 0, new RectangleF(pad, y, w, rowH), HudGlyph.Monitor, "Guest resolution", resMeta, true, false, true, resMenuOpen);
            y += rowH + gap;

            DrawMenuRow(g, 1, new RectangleF(pad, y, w, rowH), HudGlyph.Refresh, "Reconnect viewer", null, canReconnect, false, false, false);
            y += rowH + gap;

            DrawMenuRow(g, 2, new RectangleF(pad, y, w, rowH), HudGlyph.ShieldCheck, "Setup and repair", null, true, false, false, false);
            y += rowH + 4f;

            // Hairline separator above destructive End session action
            using (var pen = new Pen(HudPalette.Hairline, 1f))
                g.DrawLine(pen, pad + 6f, y, size.Width - pad - 6f, y);
            y += 5f;

            DrawMenuRow(g, 3, new RectangleF(pad, y, w, rowH), HudGlyph.Power, "End session", null, canEndSession, true, false, false);
        }

        void DrawMenuRow(Graphics g, int index, RectangleF r, HudGlyph glyph, string text, string meta, bool enabled, bool danger, bool showChevron, bool active)
        {
            rowRects[index] = r;
            bool hov = enabled && (hoverRow == index || active);
            if (hov) {
                using (var rpath = Theme.Rounded(r, 7f))
                using (var rfill = new SolidBrush(danger ? HudPalette.DangerSoft : HudPalette.Hover))
                    g.FillPath(rfill, rpath);
            }
            Color ink = !enabled ? Theme.Faint : danger ? Theme.Bad : Theme.Text;
            float left = r.X + 10f;
            var ib = new RectangleF(left, r.Y + (r.Height - 14f) / 2f, 14f, 14f);
            if (glyph != HudGlyph.None) {
                Color iconColor = !enabled ? Theme.Faint : danger ? Theme.Bad : hov ? Theme.Accent : Theme.Muted;
                HudIcons.Draw(g, glyph, ib, iconColor, false);
            }
            left += 22f;

            float metaW = !string.IsNullOrEmpty(meta) ? HudText.Measure(meta, HudFontStyle.Mono, 11f).Width : 0f;
            float metaRight = showChevron ? 22f : 10f;
            float rightReserve = metaW > 0f ? (metaRight + metaW + 8f) : (showChevron ? 24f : 8f);
            DrawText(text, danger ? HudFontStyle.Semibold : HudFontStyle.Ui, 12.5f, ink,
                new RectangleF(left, r.Y, Math.Max(0f, r.Right - left - rightReserve), r.Height), StringAlignment.Near, true);

            if (!string.IsNullOrEmpty(meta)) {
                DrawText(meta, HudFontStyle.Mono, 11f, enabled ? Theme.Muted : Theme.Faint, new RectangleF(r.X, r.Y, r.Width - metaRight, r.Height), StringAlignment.Far);
            }
            if (showChevron) {
                var cb = new RectangleF(r.Right - 18f, r.Y + (r.Height - 11f) / 2f, 11f, 11f);
                HudIcons.Draw(g, HudGlyph.ChevronRight, cb, hov ? Theme.Muted : Theme.Faint, false);
            }
        }

        bool IsRowEnabled(int idx)
        {
            if (idx < 0 || idx >= rowRects.Length) return false;
            if (idx == 1) return canReconnect;
            if (idx == 3) return canEndSession;
            return true;
        }

        int HitRow(PointF pt)
        {
            for (int i = 0; i < rowRects.Length; i++)
                if (rowRects[i].Contains(pt) && IsRowEnabled(i)) return i;
            return -1;
        }

        void ActivateRow(int fire)
        {
            resHoverTimer.Stop();
            if (fire == 0) {
                RepaintLayered();
                if (ResolutionMenuRequested != null) ResolutionMenuRequested(this, EventArgs.Empty);
                return;
            }
            HideOverlay();
            if (fire == 1 && ReconnectClicked != null) ReconnectClicked(this, EventArgs.Empty);
            else if (fire == 2 && SetupClicked != null) SetupClicked(this, EventArgs.Empty);
            else if (fire == 3 && EndSessionClicked != null) EndSessionClicked(this, EventArgs.Empty);
        }

        public bool HandleKey(Keys key)
        {
            if (key == Keys.Down || key == Keys.Up) {
                resHoverTimer.Stop();
                int count = rowRects.Length;
                int step = key == Keys.Down ? 1 : -1;
                int start = hoverRow >= 0 && hoverRow < count
                    ? (hoverRow + step + count) % count
                    : (key == Keys.Down ? 0 : count - 1);
                for (int k = 0; k < count; k++) {
                    int cand = (start + k * step + count) % count;
                    if (IsRowEnabled(cand)) {
                        hoverRow = cand;
                        downRow = -1;
                        RepaintLayered();
                        return true;
                    }
                }
                return false;
            }
            if (key == Keys.Right) {
                if (hoverRow == 0 && IsRowEnabled(0)) {
                    resHoverTimer.Stop();
                    if (ResolutionMenuRequested != null) ResolutionMenuRequested(this, EventArgs.Empty);
                    return true;
                }
                return false;
            }
            if (key == Keys.Enter || key == Keys.Space) {
                if (hoverRow >= 0 && IsRowEnabled(hoverRow)) {
                    int fire = hoverRow;
                    downRow = -1;
                    ActivateRow(fire);
                    return true;
                }
                return false;
            }
            return false;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int idx = HitRow(PointToLogical(e.Location));
            if (idx != hoverRow) {
                hoverRow = idx;
                Cursor = idx >= 0 ? Cursors.Hand : Cursors.Default;
                if (idx == 0 && !resMenuOpen) {
                    resHoverTimer.Stop();
                    resHoverTimer.Start();
                } else {
                    resHoverTimer.Stop();
                }
                RepaintLayered();
            }
        }

        protected override void OnOverlayHidden()
        {
            resHoverTimer.Stop();
            if (hoverRow >= 0 || downRow >= 0) {
                hoverRow = downRow = -1;
                Cursor = Cursors.Default;
                InvalidateSurface();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            resHoverTimer.Stop();
            hoverRow = downRow = -1;
            RepaintLayered();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left) {
                resHoverTimer.Stop();
                downRow = HitRow(PointToLogical(e.Location));
                RepaintLayered();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            resHoverTimer.Stop();
            int hit = HitRow(PointToLogical(e.Location));
            int fire = (e.Button == MouseButtons.Left && downRow >= 0 && hit == downRow) ? hit : -1;
            downRow = -1;
            if (fire < 0) { RepaintLayered(); return; }
            ActivateRow(fire);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) resHoverTimer.Dispose();
            base.Dispose(disposing);
        }
    }

    sealed class ResolutionOption
    {
        public int Width;
        public int Height;
        public string Label = "";
        public string Meta = "";
    }

    sealed class DropdownEntry
    {
        public string Label = "";
        public string Meta = "";
        public bool Checked;
        public bool Enabled = true;
        public bool SeparatorBefore;
        public Action OnClick;
    }

    // Shared rounded dark-glass floating dropdown used by both Streaming Host selector and Session -> Guest Resolution.
    sealed class DropdownForm : HudForm
    {
        readonly List<DropdownEntry> entries = new List<DropdownEntry>();
        readonly List<RectangleF> rowRects = new List<RectangleF>();
        float logicalWidth = 220f, logicalHeight = 42f;
        int hoverIndex = -1, downIndex = -1;

        protected override Padding ShadowPad { get { return new Padding(28, 20, 28, 36); } }

        public bool IsOpen { get { return Visible; } }
        public int EntryCount { get { return entries.Count; } }

        public void Open(IList<DropdownEntry> items, Rectangle anchorScreen, bool preferSide, float minLogicalWidth, float scale)
        {
            entries.Clear();
            if (items != null) entries.AddRange(items);
            hoverIndex = downIndex = -1;
            InvalidateSurface();
            MeasureLogical(minLogicalWidth);

            int pw = (int)Math.Ceiling(logicalWidth * scale);
            int ph = (int)Math.Ceiling(logicalHeight * scale);
            Screen scr = Screen.FromPoint(anchorScreen.Location);
            Rectangle work = scr.WorkingArea.Contains(anchorScreen.Location) ? scr.WorkingArea : scr.Bounds;
            int x, y;
            if (preferSide) {
                x = anchorScreen.Right + (int)Math.Round(6 * scale);
                y = anchorScreen.Top - (int)Math.Round(6 * scale);
                if (x + pw > work.Right - 6) x = anchorScreen.Left - pw - (int)Math.Round(6 * scale);
                x = Math.Max(work.Left + 6, Math.Min(work.Right - pw - 6, x));
                y = Math.Max(work.Top + 6, Math.Min(work.Bottom - ph - 6, y));
            } else {
                x = anchorScreen.Left;
                y = anchorScreen.Bottom + (int)Math.Round(4 * scale);
                if (y + ph > work.Bottom - 6) y = anchorScreen.Top - ph - (int)Math.Round(4 * scale);
                x = Math.Max(work.Left + 6, Math.Min(work.Right - pw - 6, x));
                y = Math.Max(work.Top + 6, Math.Min(work.Bottom - ph - 6, y));
            }
            ShowOverlay(new Rectangle(x, y, pw, ph), 255, scale);
            Win32.BringToFrontNoActivate(Handle);
        }

        void MeasureLogical(float minLogicalWidth)
        {
            const float pad = 6f, rowH = 30f, gap = 2f, sepH = 9f;
            float maxW = minLogicalWidth;
            float h = pad * 2f;
            for (int i = 0; i < entries.Count; i++) {
                DropdownEntry item = entries[i];
                if (item.SeparatorBefore && i > 0) h += sepH;
                else if (i > 0) h += gap;
                h += rowH;
                float lw = 12f + 28f + HudText.Measure(item.Label, HudFontStyle.Ui, 12f).Width + 14f;
                if (!string.IsNullOrEmpty(item.Meta)) lw += 14f + HudText.Measure(item.Meta, HudFontStyle.Mono, 11f).Width;
                if (lw > maxW) maxW = lw;
            }
            logicalWidth = Math.Min(360f, maxW);
            logicalHeight = Math.Max(42f, h);
        }

        protected override void PaintSurface(Graphics g, SizeF size)
        {
            DrawCard(g, size, 10f, 8f, 18f, 150);

            rowRects.Clear();
            const float pad = 6f, rowH = 30f, gap = 2f;
            float y = pad, w = size.Width - pad * 2f;

            for (int i = 0; i < entries.Count; i++) {
                DropdownEntry item = entries[i];
                if (item.SeparatorBefore && i > 0) {
                    y += 4f;
                    using (var pen = new Pen(HudPalette.Hairline, 1f))
                        g.DrawLine(pen, pad + 6f, y, size.Width - pad - 6f, y);
                    y += 5f;
                } else if (i > 0) {
                    y += gap;
                }

                var r = new RectangleF(pad, y, w, rowH);
                rowRects.Add(r);
                bool hov = item.Enabled && hoverIndex == i;
                if (hov) {
                    using (var rpath = Theme.Rounded(r, 7f))
                    using (var rfill = new SolidBrush(downIndex == i ? HudPalette.IconActive : HudPalette.Hover))
                        g.FillPath(rfill, rpath);
                }
                if (item.Checked) {
                    var cb = new RectangleF(r.X + 9f, r.Y + (r.Height - 13f) / 2f, 13f, 13f);
                    HudIcons.Draw(g, HudGlyph.Check, cb, Theme.Accent, false);
                }
                float textLeft = r.X + 28f;
                float metaW = !string.IsNullOrEmpty(item.Meta) ? HudText.Measure(item.Meta, HudFontStyle.Mono, 11f).Width : 0f;
                float rightReserve = metaW > 0f ? (metaW + 20f) : 10f;
                Color ink = !item.Enabled ? Theme.Faint : item.Checked ? HudPalette.PureWhite : Theme.Text;
                DrawText(item.Label, HudFontStyle.Ui, 12f, ink, new RectangleF(textLeft, r.Y, Math.Max(0f, r.Right - textLeft - rightReserve), r.Height), StringAlignment.Near, true);

                if (!string.IsNullOrEmpty(item.Meta)) {
                    DrawText(item.Meta, HudFontStyle.Mono, 11f, !item.Enabled ? Theme.Faint : item.Checked ? Theme.Accent : Theme.Muted, new RectangleF(r.X, r.Y, r.Width - 10f, r.Height), StringAlignment.Far);
                }
                y += rowH;
            }
        }

        public bool HandleKey(Keys key)
        {
            if (key == Keys.Left) {
                HideOverlay();
                return true;
            }
            if (entries.Count == 0) return false;
            if (key == Keys.Down || key == Keys.Up) {
                int step = key == Keys.Down ? 1 : -1;
                int start = hoverIndex >= 0 && hoverIndex < entries.Count
                    ? (hoverIndex + step + entries.Count) % entries.Count
                    : (key == Keys.Down ? 0 : entries.Count - 1);
                for (int k = 0; k < entries.Count; k++) {
                    int cand = (start + k * step + entries.Count) % entries.Count;
                    if (entries[cand].Enabled) {
                        hoverIndex = cand;
                        downIndex = -1;
                        RepaintLayered();
                        return true;
                    }
                }
                return false;
            }
            if (key == Keys.Enter || key == Keys.Space) {
                if (hoverIndex >= 0 && hoverIndex < entries.Count && entries[hoverIndex].Enabled) {
                    Action callback = entries[hoverIndex].OnClick;
                    downIndex = -1;
                    HideOverlay();
                    if (callback != null) callback();
                    return true;
                }
                return false;
            }
            return false;
        }

        int HitRow(PointF pt)
        {
            for (int i = 0; i < rowRects.Count && i < entries.Count; i++)
                if (rowRects[i].Contains(pt) && entries[i].Enabled) return i;
            return -1;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int idx = HitRow(PointToLogical(e.Location));
            if (idx != hoverIndex) {
                hoverIndex = idx;
                Cursor = idx >= 0 ? Cursors.Hand : Cursors.Default;
                RepaintLayered();
            }
        }

        protected override void OnOverlayHidden()
        {
            if (hoverIndex != -1 || downIndex != -1) {
                hoverIndex = downIndex = -1;
                Cursor = Cursors.Default;
                InvalidateSurface();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            hoverIndex = downIndex = -1;
            RepaintLayered();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left) { downIndex = HitRow(PointToLogical(e.Location)); RepaintLayered(); }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            int hit = HitRow(PointToLogical(e.Location));
            int fire = (e.Button == MouseButtons.Left && downIndex >= 0 && hit == downIndex && hit < entries.Count && entries[hit].Enabled) ? hit : -1;
            downIndex = -1;
            if (fire < 0) { RepaintLayered(); return; }
            Action callback = entries[fire].OnClick;
            HideOverlay();
            if (callback != null) callback();
        }
    }

    sealed class QuickAppEntry
    {
        public string Id = "";
        public string Name = "";
        public string Path = "";
    }

    // 248px Quick-Launch "Launch in Annex" Popover below the top Pill Dock.
    sealed class AppsPopoverForm : HudForm
    {
        readonly List<QuickAppEntry> apps = new List<QuickAppEntry>();
        readonly List<RectangleF> appRects = new List<RectangleF>();
        readonly Dictionary<string, Bitmap> iconCache = new Dictionary<string, Bitmap>(StringComparer.OrdinalIgnoreCase);
        RectangleF browseRect;
        string emptyMessage = "Loading apps...";
        int totalAppCount;
        int hoverIndex = -1, downIndex = -1; // 0..apps.Count-1 = quick app, -2 = Browse footer

        protected override Padding ShadowPad { get { return new Padding(32, 22, 32, 42); } }

        public event Action<string> AppLaunched;
        public event EventHandler BrowseAllClicked;

        public int DisplayedCount { get { return apps.Count; } }

        public void Configure(QuickAppEntry[] list, string statusMessage)
        {
            apps.Clear();
            totalAppCount = 0;
            if (list != null) {
                for (int i = 0; i < list.Length; i++) {
                    if (list[i] != null && !string.IsNullOrEmpty(list[i].Name)) {
                        totalAppCount++;
                        if (apps.Count < 6) apps.Add(list[i]);
                    }
                }
            }
            emptyMessage = string.IsNullOrEmpty(statusMessage) ? "No apps discovered yet" : statusMessage;
            hoverIndex = downIndex = -1;
            RepaintLayered();
        }

        Bitmap GetAppIcon(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            Bitmap cached;
            if (iconCache.TryGetValue(path, out cached)) return cached;
            if (!File.Exists(path)) return null;
            Bitmap bmp = null;
            try {
                using (Icon icon = Icon.ExtractAssociatedIcon(path)) {
                    if (icon != null) bmp = icon.ToBitmap();
                }
            } catch {
                bmp = null;
            }
            iconCache[path] = bmp;
            return bmp;
        }

        float EmptyBlockHeight()
        {
            // Card inner text width: 248 - 16 outer pad - 16 inner pad = 216 logical px
            float h = HudText.MeasureWrappedHeight(emptyMessage, HudFontStyle.Ui, 12f, 216f);
            return Math.Max(32f, Math.Min(96f, h + 10f));
        }

        public Size DesiredSize(float scale)
        {
            float bodyH = apps.Count > 0
                ? (apps.Count * 32f + (apps.Count - 1) * 2f)
                : EmptyBlockHeight();
            // 10 top + 18 header + 6 gap + bodyH + 9 divider + 32 footer + 8 bottom
            float lh = 10f + 18f + 6f + bodyH + 9f + 32f + 8f;
            return new Size((int)Math.Round(248 * scale), (int)Math.Round(lh * scale));
        }

        protected override void PaintSurface(Graphics g, SizeF size)
        {
            DrawCard(g, size);

            const float pad = 8f, rowH = 32f, gap = 2f;
            float w = size.Width - pad * 2f;
            DrawText("Launch in Annex", HudFontStyle.Semibold, 12.5f, Theme.Text, new RectangleF(pad + 6f, 10f, w - 12f, 18f));

            float y = 34f;
            appRects.Clear();
            if (apps.Count == 0) {
                float eh = EmptyBlockHeight();
                bool multiLine = eh > 34f;
                DrawText(emptyMessage, HudFontStyle.Ui, 12f, Theme.Muted,
                    new RectangleF(pad + 8f, multiLine ? y + 4f : y, w - 16f, multiLine ? eh - 8f : eh),
                    StringAlignment.Near, false, multiLine ? StringAlignment.Near : StringAlignment.Center, true);
                y += eh;
            } else {
                for (int i = 0; i < apps.Count; i++) {
                    if (i > 0) y += gap;
                    var r = new RectangleF(pad, y, w, rowH);
                    appRects.Add(r);
                    if (hoverIndex == i) {
                        using (var rpath = Theme.Rounded(r, 7f))
                        using (var rfill = new SolidBrush(downIndex == i ? HudPalette.IconActive : HudPalette.Hover))
                            g.FillPath(rfill, rpath);
                    }
                    Bitmap appIcon = GetAppIcon(apps[i].Path);
                    if (appIcon != null) {
                        var ib = new RectangleF(r.X + 9f, r.Y + (r.Height - 16f) / 2f, 16f, 16f);
                        InterpolationMode prevInterp = g.InterpolationMode;
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        try {
                            g.DrawImage(appIcon, ib);
                        } finally {
                            g.InterpolationMode = prevInterp;
                        }
                    } else {
                        var ib = new RectangleF(r.X + 10f, r.Y + (r.Height - 14f) / 2f, 14f, 14f);
                        HudIcons.Draw(g, HudGlyph.AppWindow, ib, hoverIndex == i ? Theme.Accent : Theme.Muted, false);
                    }
                    float textLeft = r.X + 33f;
                    DrawText(apps[i].Name, HudFontStyle.Ui, 12.5f, Theme.Text, new RectangleF(textLeft, r.Y, r.Right - textLeft - 10f, r.Height), StringAlignment.Near, true);
                    y += rowH;
                }
            }

            y += 4f;
            using (var pen = new Pen(HudPalette.Hairline, 1f))
                g.DrawLine(pen, pad + 6f, y, size.Width - pad - 6f, y);
            y += 5f;

            browseRect = new RectangleF(pad, y, w, rowH);
            if (hoverIndex == -2) {
                using (var rpath = Theme.Rounded(browseRect, 7f))
                using (var rfill = new SolidBrush(downIndex == -2 ? HudPalette.IconActive : HudPalette.Hover))
                    g.FillPath(rfill, rpath);
            }
            var grid = new RectangleF(browseRect.X + 10f, browseRect.Y + (rowH - 15f) / 2f, 15f, 15f);
            HudIcons.Draw(g, HudGlyph.AppGrid, grid, Theme.Accent, false);
            string footerText = totalAppCount > apps.Count ? $"All apps ({totalAppCount})" : "Browse apps";
            DrawText(footerText, HudFontStyle.Semibold, 12.5f, Theme.Accent, new RectangleF(browseRect.X + 33f, browseRect.Y, browseRect.Width - 55f, browseRect.Height));
            var chev = new RectangleF(browseRect.Right - 18f, browseRect.Y + (browseRect.Height - 11f) / 2f, 11f, 11f);
            HudIcons.Draw(g, HudGlyph.ChevronRight, chev, Theme.Accent, false);
        }

        public bool HandleKey(Keys key)
        {
            if (key == Keys.Down || key == Keys.Up) {
                int totalSlots = apps.Count + 1;
                int pos = (hoverIndex >= 0 && hoverIndex < apps.Count) ? hoverIndex : (hoverIndex == -2 ? apps.Count : -1);
                int nextPos;
                if (key == Keys.Down)
                    nextPos = pos < 0 ? 0 : (pos + 1) % totalSlots;
                else
                    nextPos = pos < 0 ? (totalSlots - 1) : (pos + totalSlots - 1) % totalSlots;
                hoverIndex = nextPos == apps.Count ? -2 : nextPos;
                downIndex = -1;
                RepaintLayered();
                return true;
            }
            if (key == Keys.Enter || key == Keys.Space) {
                if (hoverIndex == -2) {
                    downIndex = -1;
                    HideOverlay();
                    if (BrowseAllClicked != null) BrowseAllClicked(this, EventArgs.Empty);
                    return true;
                }
                if (hoverIndex >= 0 && hoverIndex < apps.Count) {
                    string appId = apps[hoverIndex].Id;
                    downIndex = -1;
                    HideOverlay();
                    if (AppLaunched != null) AppLaunched(appId);
                    return true;
                }
                return false;
            }
            return false;
        }

        int Hit(PointF pt)
        {
            for (int i = 0; i < appRects.Count; i++)
                if (appRects[i].Contains(pt)) return i;
            if (browseRect.Contains(pt)) return -2;
            return -1;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int idx = Hit(PointToLogical(e.Location));
            if (idx != hoverIndex) {
                hoverIndex = idx;
                Cursor = idx != -1 ? Cursors.Hand : Cursors.Default;
                RepaintLayered();
            }
        }

        protected override void OnOverlayHidden()
        {
            if (hoverIndex != -1 || downIndex != -1) {
                hoverIndex = downIndex = -1;
                Cursor = Cursors.Default;
                InvalidateSurface();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            hoverIndex = downIndex = -1;
            RepaintLayered();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left) { downIndex = Hit(PointToLogical(e.Location)); RepaintLayered(); }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            int hit = Hit(PointToLogical(e.Location));
            int fire = (e.Button == MouseButtons.Left && downIndex != -1 && hit == downIndex) ? hit : -1;
            downIndex = -1;
            if (fire == -1) { RepaintLayered(); return; }
            HideOverlay();
            if (fire == -2) {
                if (BrowseAllClicked != null) BrowseAllClicked(this, EventArgs.Empty);
            } else if (fire >= 0 && fire < apps.Count) {
                if (AppLaunched != null) AppLaunched(apps[fire].Id);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) {
                foreach (Bitmap bmp in iconCache.Values) {
                    if (bmp != null) bmp.Dispose();
                }
                iconCache.Clear();
            }
            base.Dispose(disposing);
        }
    }
}
