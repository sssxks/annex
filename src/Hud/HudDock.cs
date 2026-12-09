using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace Annex.Hud
{
    // Soft feathered #89b4fa outward glow radiating strictly outside the window's 8px Win11 rounded corners,
    // paired with DWM's native 1px accent border so zero pixels overlap the child desktop.
    sealed class TakeoverFrameForm : HudForm
    {
        public bool RoundedCorners = true;
        protected override bool ClickThrough { get { return true; } }
        protected override Padding ShadowPad { get { return new Padding(14); } }

        protected override void PaintSurface(Graphics g, SizeF size)
        {
            float radius = RoundedCorners ? 8f : 0f;
            var winRect = new RectangleF(0f, 0f, size.Width, size.Height);
            GraphicsState saved = g.Save();
            try {
                using (var inner = Theme.Rounded(winRect, radius)) {
                    g.SetClip(inner, CombineMode.Exclude);
                    const int steps = 8;
                    for (int i = steps; i >= 1; i--) {
                        float t = i / (float)steps;
                        float spread = 11.5f * t;
                        int alpha = Math.Max(2, (int)Math.Round(76f * (1f - t) * (1f - t) + 3f));
                        RectangleF gr = RectangleF.Inflate(winRect, spread, spread);
                        using (var gp = Theme.Rounded(gr, radius + spread * 0.72f))
                        using (var fill = new SolidBrush(Color.FromArgb(alpha, Theme.Accent)))
                            g.FillPath(fill, gp);
                    }
                }
            } finally {
                g.Restore(saved);
            }
        }
    }

    // Top-right 28x28 circular controls: [ Pin ] [ Minus (Hide to tray) ] when connected/booting,
    // plus [ Close ] only when disconnected (0 ms exit with no active child session).
    sealed class CornerHudForm : HudForm
    {
        readonly HudTip tip;
        readonly AnnexButton pinProxy, trayProxy, closeProxy;
        readonly RectangleF[] circles = new RectangleF[3];
        int hoverIndex = -1, downIndex = -1;
        bool pinned, showClose = true;

        protected override Padding ShadowPad { get { return new Padding(8, 5, 8, 12); } }

        public CornerHudForm(HudTip sharedTip, Control proxyParent, EventHandler onPin, EventHandler onTray, EventHandler onClose)
        {
            tip = sharedTip;
            pinProxy = MakeProxy("Pin on top", onPin);
            trayProxy = MakeProxy("Minimize to tray", onTray);
            closeProxy = MakeProxy("Close", onClose);
            (proxyParent ?? this).Controls.AddRange(new Control[] { pinProxy, trayProxy, closeProxy });
        }

        public bool Pinned
        {
            get { return pinned; }
            set { if (pinned == value) return; pinned = value; pinProxy.AccessibleName = value ? "Unpin from top" : "Pin on top"; RepaintLayered(); }
        }

        public bool ShowClose
        {
            get { return showClose; }
            set { if (showClose == value) return; showClose = value; hoverIndex = downIndex = -1; RepaintLayered(); }
        }

        public Size DesiredSize(float scale)
        {
            int count = showClose ? 3 : 2;
            float lw = 28f * count + 5f * (count - 1) + 2f;
            return new Size((int)Math.Ceiling(lw * scale), (int)Math.Ceiling(30f * scale));
        }

        protected override void PaintSurface(Graphics g, SizeF size)
        {
            const float d = 28f, gap = 5f;
            int count = showClose ? 3 : 2;
            HudGlyph[] glyphs = { HudGlyph.Pin, HudGlyph.Minus, HudGlyph.Close };
            circles[2] = RectangleF.Empty;
            for (int i = 0; i < count; i++) {
                var rect = new RectangleF(1f + i * (d + gap), 1f, d, d);
                circles[i] = rect;
                bool hov = hoverIndex == i, dn = downIndex == i;
                bool isClose = i == 2, isPin = i == 0 && pinned;
                Color bg = isClose && hov ? HudPalette.CloseHover
                    : isPin ? Color.FromArgb(228, 30, 40, 60)
                    : dn ? Color.FromArgb(240, 44, 50, 68)
                    : hov ? Color.FromArgb(236, HudPalette.Hover)
                    : HudPalette.CornerGlass;
                Color border = isClose && hov ? Theme.Bad
                    : isPin ? Color.FromArgb(140, Theme.Accent)
                    : HudPalette.Hairline;
                Color ink = isClose && hov ? HudPalette.AppBg
                    : isPin ? Theme.Accent
                    : Theme.Text;

                HudShadow.DrawEllipse(g, rect, 3.5f, 7f, 88);
                using (var fill = new SolidBrush(bg)) g.FillEllipse(fill, rect);
                using (var pen = new Pen(border, 1f)) g.DrawEllipse(pen, rect);
                float pad = i == 0 ? 7.5f : 7f;
                HudIcons.Draw(g, glyphs[i], RectangleF.Inflate(rect, -pad, -pad), ink, isPin);
            }
        }

        int HitIndex(PointF pt)
        {
            int count = showClose ? 3 : 2;
            for (int i = 0; i < count; i++) {
                RectangleF r = circles[i];
                float dx = pt.X - (r.X + r.Width / 2f), dy = pt.Y - (r.Y + r.Height / 2f), rad = r.Width / 2f;
                if (dx * dx + dy * dy <= rad * rad) return i;
            }
            return -1;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int idx = HitIndex(PointToLogical(e.Location));
            if (idx != hoverIndex) {
                hoverIndex = idx;
                Cursor = idx >= 0 ? Cursors.Hand : Cursors.Default;
                RepaintLayered();
                if (idx < 0) tip.HideTip();
                else {
                    RectangleF r = circles[idx];
                    bool rightEdge = idx == (showClose ? 2 : 1);
                    Point anchor = LogicalToScreen(new PointF(rightEdge ? r.Right : r.X + r.Width / 2f, r.Bottom));
                    string label = idx == 0 ? (pinned ? "Unpin from top" : "Pin on top") : idx == 1 ? "Minimize to tray" : "Close Annex";
                    tip.ShowFor(anchor, label, null, true, rightEdge, OverlayScale);
                }
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (hoverIndex >= 0 || downIndex >= 0) { hoverIndex = downIndex = -1; RepaintLayered(); }
            tip.HideTip();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left) { downIndex = HitIndex(PointToLogical(e.Location)); tip.HideTip(); RepaintLayered(); }
        }

        protected override void OnOverlayHidden()
        {
            if (hoverIndex >= 0 || downIndex >= 0) {
                hoverIndex = downIndex = -1;
                Cursor = Cursors.Default;
                InvalidateSurface();
            }
            tip.HideTip();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            int hit = HitIndex(PointToLogical(e.Location));
            int fire = (e.Button == MouseButtons.Left && downIndex >= 0 && hit == downIndex) ? hit : -1;
            downIndex = -1;
            RepaintLayered();
            if (fire == 0) pinProxy.PerformClick();
            else if (fire == 1) trayProxy.PerformClick();
            else if (fire == 2) closeProxy.PerformClick();
        }
    }

    // Compact Floating Bottom Pill Dock supporting 3 modes:
    // - Connected:    [ Takeover / Release ] [ App+ ] [ Cast (+dot) ] [ Ellipsis ] [ Fullscreen ]
    // - Disconnected: [ Cast (+dot) ] [ Ellipsis ] [ Fullscreen ] (single CTA lives on the Stage)
    // - Booting:      [ Cancel ] [ Setup & repair ]
    sealed class PillDockForm : HudForm
    {
        sealed class Slot
        {
            public AnnexButton Proxy;
            public HudGlyph Glyph;
            public string Label = "";
            public string Tip = "";
            public string Shortcut = "";
            public bool IsPrimary;
            public bool IsArmed;
            public bool IsActive;
            public bool ShowGreenDot;
            public bool Visible = true;
            public RectangleF Bounds;
        }

        readonly HudTip tip;
        readonly Slot primarySlot, appSlot, hostSlot, sessionSlot, fullscreenSlot;
        readonly Slot[] slots;
        RectangleF bootCancelBounds, bootSetupBounds;
        bool isConnected, isBooting, canBootSetup = true;
        int hoverIndex = -1, downIndex = -1; // normal mode: slot index 0..4; boot mode: 0=Cancel, 1=Setup
        float nudgeAngleDeg, nudgeGlow;

        protected override Padding ShadowPad { get { return new Padding(20, 10, 20, 24); } }

        public event EventHandler CancelClicked, SetupClicked;
        public bool HasVisiblePrimary { get { return isConnected && !isBooting; } }
        public bool InBootMode { get { return isBooting; } }

        public void SetTakeoverNudge(float angleDeg, float glow)
        {
            if (Math.Abs(nudgeAngleDeg - angleDeg) < 0.01f && Math.Abs(nudgeGlow - glow) < 0.01f) return;
            nudgeAngleDeg = angleDeg;
            nudgeGlow = glow;
            RepaintLayered();
        }

        public PillDockForm(HudTip sharedTip, Control proxyParent, EventHandler onPrimary, EventHandler onOpenApp,
            EventHandler onHost, EventHandler onSession, EventHandler onFullscreen)
        {
            tip = sharedTip;
            primarySlot = new Slot { Proxy = MakeProxy("Start desktop", onPrimary), Glyph = HudGlyph.Pointer, Label = "Takeover", IsPrimary = true };
            appSlot = new Slot { Proxy = MakeProxy("Open app", onOpenApp), Glyph = HudGlyph.AppWindowPlus, Tip = "Open app" };
            hostSlot = new Slot { Proxy = MakeProxy("Streaming host", onHost), Glyph = HudGlyph.Cast, Tip = "Streaming host" };
            sessionSlot = new Slot { Proxy = MakeProxy("Session", onSession), Glyph = HudGlyph.Ellipsis, Tip = "Session" };
            fullscreenSlot = new Slot { Proxy = MakeProxy("Fullscreen", onFullscreen), Glyph = HudGlyph.Maximize, Tip = "Fullscreen", Shortcut = "F11" };
            slots = new[] { primarySlot, appSlot, hostSlot, sessionSlot, fullscreenSlot };
            Control host = proxyParent ?? this;
            foreach (Slot s in slots) host.Controls.Add(s.Proxy);
        }

        public void Configure(bool connected, bool setupReady, bool booting, bool busy, bool ending, ViewerInputMode inputMode,
            bool hostRunning, bool appsPopoverOpen, bool hostPopoverOpen, bool sessionPopoverOpen, bool isFullscreen)
        {
            isConnected = connected;
            isBooting = !connected && booting;
            canBootSetup = !ending;

            if (!setupReady) {
                primarySlot.Label = "Setup";
                primarySlot.Proxy.Text = primarySlot.Proxy.AccessibleName = "Setup / repair";
                primarySlot.Glyph = HudGlyph.ShieldCheck;
                primarySlot.IsArmed = false;
                primarySlot.Proxy.Enabled = !ending;
                primarySlot.Tip = "Run one-time setup";
                primarySlot.Shortcut = "";
            } else if (!connected) {
                primarySlot.Label = "Attach";
                primarySlot.Proxy.Text = primarySlot.Proxy.AccessibleName = "Start desktop";
                primarySlot.Glyph = HudGlyph.Play;
                primarySlot.IsArmed = false;
                primarySlot.Proxy.Enabled = !ending;
                primarySlot.Tip = "Attach Annex desktop";
                primarySlot.Shortcut = "";
            } else if (inputMode == ViewerInputMode.ViewOnly) {
                primarySlot.Label = "Takeover";
                primarySlot.Proxy.Text = primarySlot.Proxy.AccessibleName = "Takeover";
                primarySlot.Glyph = HudGlyph.Pointer;
                primarySlot.IsArmed = false;
                primarySlot.Proxy.Enabled = !ending;
                primarySlot.Tip = "";
                primarySlot.Shortcut = "";
            } else {
                primarySlot.Label = "Release";
                primarySlot.Proxy.Text = primarySlot.Proxy.AccessibleName = "Release";
                primarySlot.Glyph = HudGlyph.LockOpen;
                primarySlot.IsArmed = true;
                primarySlot.Proxy.Enabled = true;
                primarySlot.Tip = "Release input";
                primarySlot.Shortcut = "";
            }

            // Disconnected dock omits duplicate Attach & disabled App+ (single CTA lives on the Stage).
            primarySlot.Visible = connected && !isBooting;
            appSlot.Visible = connected && !isBooting;
            appSlot.IsActive = appsPopoverOpen;
            appSlot.Proxy.Enabled = connected && !busy && !ending;

            hostSlot.Visible = !isBooting;
            hostSlot.ShowGreenDot = hostRunning;
            hostSlot.IsActive = hostPopoverOpen;
            hostSlot.Proxy.Enabled = !ending;

            sessionSlot.Visible = !isBooting;
            sessionSlot.IsActive = sessionPopoverOpen;
            sessionSlot.Proxy.Enabled = true;

            fullscreenSlot.Visible = !isBooting;
            fullscreenSlot.Glyph = isFullscreen ? HudGlyph.Minimize : HudGlyph.Maximize;
            fullscreenSlot.Proxy.Text = fullscreenSlot.Proxy.AccessibleName = isFullscreen ? "Exit fullscreen" : "Fullscreen";
            fullscreenSlot.Tip = isFullscreen ? "Exit fullscreen" : "Fullscreen";
            RepaintLayered();
        }

        SizeF LayoutLogical()
        {
            const float h = 44f, btnH = 30f, top = (h - btnH) / 2f, gap = 5f;
            float x = 7f;
            if (isBooting) {
                for (int i = 0; i < slots.Length; i++) slots[i].Bounds = RectangleF.Empty;
                float cw = HudText.Measure("Cancel", HudFontStyle.Semibold, 12.5f).Width + 24f;
                bootCancelBounds = new RectangleF(x, top, cw, btnH);
                x += cw + gap;
                bootSetupBounds = new RectangleF(x, top, btnH, btnH);
                x += btnH;
                return new SizeF(x + 7f, h);
            }
            bootCancelBounds = bootSetupBounds = RectangleF.Empty;
            bool any = false;
            for (int i = 0; i < slots.Length; i++) {
                Slot s = slots[i];
                if (!s.Visible) { s.Bounds = RectangleF.Empty; continue; }
                if (any) x += gap;
                if (s.IsPrimary) {
                    float tw = HudText.Measure(s.Label, HudFontStyle.Semibold, 12.5f).Width;
                    float pw = 13f + 14f + 7f + tw + 13f;
                    s.Bounds = new RectangleF(x, top, pw, btnH);
                    x += pw;
                } else {
                    s.Bounds = new RectangleF(x, top, btnH, btnH);
                    x += btnH;
                }
                any = true;
            }
            return new SizeF(x + 7f, h);
        }

        public Size DesiredSize(float scale)
        {
            SizeF logical = LayoutLogical();
            return new Size((int)Math.Ceiling(logical.Width * scale), (int)Math.Round(logical.Height * scale));
        }

        protected override void PaintSurface(Graphics g, SizeF size)
        {
            LayoutLogical();
            var outer = new RectangleF(0.5f, 0.5f, size.Width - 1f, size.Height - 1f);
            HudShadow.DrawRounded(g, outer, outer.Height / 2f, 9f, 18f, 145);
            using (var path = Theme.Rounded(outer, outer.Height / 2f)) {
                using (var fill = new SolidBrush(HudPalette.HudGlass)) g.FillPath(fill, path);
                using (var pen = new Pen(HudPalette.Hairline, 1f)) g.DrawPath(pen, path);
            }

            if (isBooting) {
                bool cancelHov = hoverIndex == 0, cancelDn = downIndex == 0;
                using (var cpath = Theme.Rounded(bootCancelBounds, bootCancelBounds.Height / 2f)) {
                    Color cbg = cancelDn ? HudPalette.IconActive : cancelHov ? HudPalette.IconHover : Color.FromArgb(18, 255, 255, 255);
                    using (var fill = new SolidBrush(cbg)) g.FillPath(fill, cpath);
                    using (var pen = new Pen(HudPalette.Hairline, 1f)) g.DrawPath(pen, cpath);
                }
                DrawText("Cancel", HudFontStyle.Semibold, 12.5f, Theme.Text, bootCancelBounds, StringAlignment.Center);

                bool setupHov = canBootSetup && hoverIndex == 1, setupDn = canBootSetup && downIndex == 1;
                if (setupHov || setupDn) {
                    using (var fill = new SolidBrush(setupDn ? HudPalette.IconActive : HudPalette.IconHover))
                        g.FillEllipse(fill, bootSetupBounds);
                }
                HudIcons.Draw(g, HudGlyph.ShieldCheck, RectangleF.Inflate(bootSetupBounds, -7.5f, -7.5f), canBootSetup ? Theme.Text : Theme.Faint, false);
                return;
            }

            for (int i = 0; i < slots.Length; i++) {
                Slot s = slots[i];
                if (!s.Visible) continue;
                RectangleF r = s.Bounds;
                bool enabled = s.Proxy.Enabled;
                bool hov = enabled && hoverIndex == i;
                bool dn = enabled && downIndex == i;

                if (s.IsPrimary) {
                    bool nudging = !s.IsArmed && (Math.Abs(nudgeAngleDeg) > 0.01f || nudgeGlow > 0.01f);
                    PointF pivot = new PointF(r.X + r.Width / 2f, r.Y + r.Height / 2f);
                    GraphicsState saved = null;
                    if (nudging) {
                        saved = g.Save();
                        g.TranslateTransform(pivot.X, pivot.Y);
                        g.RotateTransform(nudgeAngleDeg);
                        g.TranslateTransform(-pivot.X, -pivot.Y);
                    }
                    using (var ppath = Theme.Rounded(r, r.Height / 2f)) {
                        Color bg = !enabled ? HudPalette.Elevated
                            : s.IsArmed ? (hov ? Color.FromArgb(158, 196, 255) : Theme.Accent)
                            : (hov ? HudPalette.PureWhite : HudPalette.OffWhite);
                        if (dn && enabled) bg = s.IsArmed ? Theme.Accent2 : Color.FromArgb(215, 224, 245);
                        if (nudging && nudgeGlow > 0.01f) {
                            using (var glowPen = new Pen(Color.FromArgb((int)Math.Round(nudgeGlow * 185f), Theme.Accent), 2.5f))
                                g.DrawPath(glowPen, ppath);
                        }
                        using (var fill = new SolidBrush(bg)) g.FillPath(fill, ppath);
                    }
                    Color ink = enabled ? HudPalette.AppBg : Theme.Faint;
                    var ib = new RectangleF(r.X + 12f, r.Y + (r.Height - 14f) / 2f, 14f, 14f);
                    HudIcons.Draw(g, s.Glyph, ib, ink, false);
                    if (saved != null) g.Restore(saved);
                    var tb = new RectangleF(ib.Right + 7f, r.Y, r.Right - ib.Right - 10f, r.Height);
                    DrawText(s.Label, HudFontStyle.Semibold, 12.5f, ink, tb, StringAlignment.Near, false, StringAlignment.Center,
                        false, nudging ? nudgeAngleDeg : 0f, pivot);
                } else {
                    if (s.IsActive || hov || dn) {
                        using (var fill = new SolidBrush(dn || s.IsActive ? HudPalette.IconActive : HudPalette.IconHover))
                            g.FillEllipse(fill, r);
                    }
                    Color ink = enabled ? Theme.Text : Theme.Faint;
                    var ib = new RectangleF(r.X + (r.Width - 15f) / 2f, r.Y + (r.Height - 15f) / 2f, 15f, 15f);
                    HudIcons.Draw(g, s.Glyph, ib, ink, s.IsActive);

                    if (s.ShowGreenDot) {
                        var dotRect = new RectangleF(r.Right - 10.5f, r.Y + 4.5f, 6f, 6f);
                        // Dark knockout ring separates the active status dot from the Cast icon corner stroke.
                        using (var ko = new SolidBrush(HudPalette.AppBg))
                            g.FillEllipse(ko, RectangleF.Inflate(dotRect, 1.5f, 1.5f));
                        using (var df = new SolidBrush(Theme.Good))
                            g.FillEllipse(df, dotRect);
                    }
                }
            }
        }

        int HitSlot(PointF pt)
        {
            if (isBooting) {
                if (bootCancelBounds.Contains(pt)) return 0;
                if (bootSetupBounds.Contains(pt)) return 1;
                return -1;
            }
            for (int i = 0; i < slots.Length; i++)
                if (slots[i].Visible && slots[i].Bounds.Contains(pt)) return i;
            return -1;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int idx = HitSlot(PointToLogical(e.Location));
            if (idx != hoverIndex) {
                hoverIndex = idx;
                if (isBooting) {
                    bool active = idx == 0 || (idx == 1 && canBootSetup);
                    Cursor = active ? Cursors.Hand : Cursors.Default;
                    RepaintLayered();
                    if (idx == 0) tip.ShowFor(LogicalToScreen(new PointF(bootCancelBounds.X + bootCancelBounds.Width / 2f, 0f)), "Cancel attach", "Esc", false, false, OverlayScale);
                    else if (idx == 1 && canBootSetup) tip.ShowFor(LogicalToScreen(new PointF(bootSetupBounds.X + bootSetupBounds.Width / 2f, 0f)), "Setup and repair", null, false, false, OverlayScale);
                    else tip.HideTip();
                    return;
                }
                Cursor = idx >= 0 && slots[idx].Proxy.Enabled ? Cursors.Hand : Cursors.Default;
                RepaintLayered();
                if (idx < 0 || !slots[idx].Proxy.Enabled || string.IsNullOrEmpty(slots[idx].Tip)) tip.HideTip();
                else {
                    RectangleF r = slots[idx].Bounds;
                    Point anchor = LogicalToScreen(new PointF(r.X + r.Width / 2f, 0f));
                    tip.ShowFor(anchor, slots[idx].Tip, slots[idx].Shortcut, false, false, OverlayScale);
                }
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (hoverIndex >= 0 || downIndex >= 0) { hoverIndex = downIndex = -1; RepaintLayered(); }
            tip.HideTip();
        }

        protected override void OnOverlayHidden()
        {
            if (hoverIndex >= 0 || downIndex >= 0) {
                hoverIndex = downIndex = -1;
                Cursor = Cursors.Default;
                InvalidateSurface();
            }
            tip.HideTip();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left) {
                int idx = HitSlot(PointToLogical(e.Location));
                downIndex = isBooting
                    ? ((idx == 0 || (idx == 1 && canBootSetup)) ? idx : -1)
                    : (idx >= 0 && slots[idx].Proxy.Enabled ? idx : -1);
                tip.HideTip();
                RepaintLayered();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            int hit = HitSlot(PointToLogical(e.Location));
            bool valid = isBooting
                ? (e.Button == MouseButtons.Left && downIndex >= 0 && hit == downIndex && (hit == 0 || canBootSetup))
                : (e.Button == MouseButtons.Left && downIndex >= 0 && hit == downIndex && slots[hit].Proxy.Enabled);
            int fire = valid ? hit : -1;
            downIndex = -1;
            RepaintLayered();
            if (fire < 0) return;
            if (isBooting) {
                if (fire == 0 && CancelClicked != null) CancelClicked(this, EventArgs.Empty);
                else if (fire == 1 && SetupClicked != null) SetupClicked(this, EventArgs.Empty);
            } else {
                slots[fire].Proxy.PerformClick();
            }
        }
    }

    // Top-center Fullscreen notch: [ Release / Takeover / Attach / Setup ] [ App+ (when connected) ] [ Minimize ]
    sealed class FullscreenNotchForm : HudForm
    {
        readonly HudTip tip;
        RectangleF takeoverBounds, appBounds, exitBounds;
        int hoverIndex = -1, downIndex = -1;
        bool connected, setupReady = true, armed, canOpenApp;
        float nudgeAngleDeg, nudgeGlow;

        protected override Padding ShadowPad { get { return new Padding(18, 8, 18, 20); } }

        public event EventHandler ToggleTakeoverRequested, OpenAppRequested, ExitFullscreenRequested;

        public FullscreenNotchForm(HudTip sharedTip)
        {
            tip = sharedTip;
        }

        public void SetTakeoverNudge(float angleDeg, float glow)
        {
            if (Math.Abs(nudgeAngleDeg - angleDeg) < 0.01f && Math.Abs(nudgeGlow - glow) < 0.01f) return;
            nudgeAngleDeg = angleDeg;
            nudgeGlow = glow;
            RepaintLayered();
        }

        public void Configure(bool isConnected, bool isSetupReady, bool isArmed, bool appEnabled)
        {
            connected = isConnected;
            setupReady = isSetupReady;
            armed = isConnected && isArmed;
            canOpenApp = isConnected && appEnabled;
            RepaintLayered();
        }

        string PrimaryLabel()
        {
            if (!setupReady) return "Setup";
            if (!connected) return "Attach";
            return armed ? "Release" : "Takeover";
        }

        public string CurrentPrimaryLabel { get { return PrimaryLabel(); } }
        public bool ShowsAppButton { get { return connected; } }

        HudGlyph PrimaryGlyph()
        {
            if (!setupReady) return HudGlyph.ShieldCheck;
            if (!connected) return HudGlyph.Play;
            return armed ? HudGlyph.LockOpen : HudGlyph.Pointer;
        }

        SizeF LayoutLogical()
        {
            const float h = 40f, btnH = 28f, top = (h - btnH) / 2f, gap = 5f;
            float x = 7f;
            string label = PrimaryLabel();
            float tw = HudText.Measure(label, HudFontStyle.Semibold, 12.5f).Width;
            float pw = 12f + 14f + 6f + tw + 12f;
            takeoverBounds = new RectangleF(x, top, pw, btnH);
            x += pw + gap;
            if (connected) {
                appBounds = new RectangleF(x, top, btnH, btnH);
                x += btnH + gap;
            } else {
                appBounds = RectangleF.Empty;
            }
            exitBounds = new RectangleF(x, top, btnH, btnH);
            x += btnH;
            return new SizeF(x + 7f, h);
        }

        public Size DesiredSize(float scale)
        {
            SizeF logical = LayoutLogical();
            return new Size((int)Math.Ceiling(logical.Width * scale), (int)Math.Round(logical.Height * scale));
        }

        protected override void PaintSurface(Graphics g, SizeF size)
        {
            LayoutLogical();
            var outer = new RectangleF(0.5f, 0.5f, size.Width - 1f, size.Height - 1f);
            HudShadow.DrawRounded(g, outer, outer.Height / 2f, 8f, 15f, 135);
            using (var path = Theme.Rounded(outer, outer.Height / 2f)) {
                using (var fill = new SolidBrush(HudPalette.HudGlass)) g.FillPath(fill, path);
                using (var pen = new Pen(HudPalette.Hairline, 1f)) g.DrawPath(pen, path);
            }

            bool nudging = connected && !armed && (Math.Abs(nudgeAngleDeg) > 0.01f || nudgeGlow > 0.01f);
            PointF pivot = new PointF(takeoverBounds.X + takeoverBounds.Width / 2f, takeoverBounds.Y + takeoverBounds.Height / 2f);
            GraphicsState saved = null;
            if (nudging) {
                saved = g.Save();
                g.TranslateTransform(pivot.X, pivot.Y);
                g.RotateTransform(nudgeAngleDeg);
                g.TranslateTransform(-pivot.X, -pivot.Y);
            }
            using (var ppath = Theme.Rounded(takeoverBounds, takeoverBounds.Height / 2f)) {
                Color bg = armed
                    ? (downIndex == 0 ? Theme.Accent2 : hoverIndex == 0 ? Color.FromArgb(158, 196, 255) : Theme.Accent)
                    : (downIndex == 0 ? Color.FromArgb(215, 224, 245) : hoverIndex == 0 ? HudPalette.PureWhite : HudPalette.OffWhite);
                if (nudging && nudgeGlow > 0.01f) {
                    using (var glowPen = new Pen(Color.FromArgb((int)Math.Round(nudgeGlow * 185f), Theme.Accent), 2.5f))
                        g.DrawPath(glowPen, ppath);
                }
                using (var fill = new SolidBrush(bg)) g.FillPath(fill, ppath);
            }
            var ib = new RectangleF(takeoverBounds.X + 11f, takeoverBounds.Y + (takeoverBounds.Height - 14f) / 2f, 14f, 14f);
            HudIcons.Draw(g, PrimaryGlyph(), ib, HudPalette.AppBg, false);
            if (saved != null) g.Restore(saved);
            DrawText(PrimaryLabel(), HudFontStyle.Semibold, 12.5f, HudPalette.AppBg,
                new RectangleF(ib.Right + 6f, takeoverBounds.Y, takeoverBounds.Right - ib.Right - 8f, takeoverBounds.Height),
                StringAlignment.Near, false, StringAlignment.Center, false, nudging ? nudgeAngleDeg : 0f, pivot);

            if (connected) {
                if (downIndex == 1 && canOpenApp) using (var fill = new SolidBrush(HudPalette.IconActive)) g.FillEllipse(fill, appBounds);
                else if (hoverIndex == 1 && canOpenApp) using (var fill = new SolidBrush(HudPalette.IconHover)) g.FillEllipse(fill, appBounds);
                HudIcons.Draw(g, HudGlyph.AppWindowPlus, RectangleF.Inflate(appBounds, -6.5f, -6.5f), canOpenApp ? Theme.Text : Theme.Faint, false);
            }

            if (downIndex == 2) using (var fill = new SolidBrush(HudPalette.IconActive)) g.FillEllipse(fill, exitBounds);
            else if (hoverIndex == 2) using (var fill = new SolidBrush(HudPalette.IconHover)) g.FillEllipse(fill, exitBounds);
            HudIcons.Draw(g, HudGlyph.Minimize, RectangleF.Inflate(exitBounds, -6.5f, -6.5f), Theme.Text, false);
        }

        int Hit(PointF pt)
        {
            if (takeoverBounds.Contains(pt)) return 0;
            if (appBounds.Contains(pt)) return 1;
            if (exitBounds.Contains(pt)) return 2;
            return -1;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int idx = Hit(PointToLogical(e.Location));
            if (idx != hoverIndex) {
                hoverIndex = idx;
                Cursor = (idx == 0 || idx == 2 || (idx == 1 && canOpenApp)) ? Cursors.Hand : Cursors.Default;
                RepaintLayered();
                if (idx == 1 && canOpenApp) tip.ShowFor(LogicalToScreen(new PointF(appBounds.X + appBounds.Width / 2f, appBounds.Bottom)), "Open app in Annex", null, true, false, OverlayScale);
                else if (idx == 2) tip.ShowFor(LogicalToScreen(new PointF(exitBounds.X + exitBounds.Width / 2f, exitBounds.Bottom)), "Exit fullscreen", "F11", true, false, OverlayScale);
                else tip.HideTip();
            }
        }

        protected override void OnOverlayHidden()
        {
            if (hoverIndex >= 0 || downIndex >= 0) {
                hoverIndex = downIndex = -1;
                Cursor = Cursors.Default;
                InvalidateSurface();
            }
            tip.HideTip();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            hoverIndex = downIndex = -1;
            tip.HideTip();
            RepaintLayered();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left) { downIndex = Hit(PointToLogical(e.Location)); tip.HideTip(); RepaintLayered(); }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            int hit = Hit(PointToLogical(e.Location));
            int fire = (e.Button == MouseButtons.Left && downIndex >= 0 && hit == downIndex) ? hit : -1;
            downIndex = -1;
            RepaintLayered();
            if (fire == 0 && ToggleTakeoverRequested != null) ToggleTakeoverRequested(this, EventArgs.Empty);
            else if (fire == 1 && canOpenApp && OpenAppRequested != null) OpenAppRequested(this, EventArgs.Empty);
            else if (fire == 2 && ExitFullscreenRequested != null) ExitFullscreenRequested(this, EventArgs.Empty);
        }
    }

    // Selective click-through notice toast for errors and explicit user actions.
    sealed class NoticeToastForm : HudForm
    {
        string message = "";
        bool isError;
        protected override bool ClickThrough { get { return true; } }
        protected override Padding ShadowPad { get { return new Padding(16, 8, 16, 18); } }

        public void Configure(string text, bool error)
        {
            message = text ?? "";
            isError = error;
            RepaintLayered();
        }

        public Size DesiredSize(float scale)
        {
            float tw = Math.Min(360f, HudText.Measure(message, HudFontStyle.Ui, 12f).Width);
            float lw = 14f + 7f + 8f + tw + 14f;
            return new Size((int)Math.Ceiling(lw * scale), (int)Math.Round(32 * scale));
        }

        protected override void PaintSurface(Graphics g, SizeF size)
        {
            var pill = new RectangleF(0.5f, 0.5f, size.Width - 1f, size.Height - 1f);
            HudShadow.DrawRounded(g, pill, pill.Height / 2f, 6f, 13f, 130);
            Color accent = isError ? Theme.Bad : Theme.Accent;
            using (var path = Theme.Rounded(pill, pill.Height / 2f)) {
                using (var fill = new SolidBrush(Color.FromArgb(236, 15, 18, 25))) g.FillPath(fill, path);
                using (var pen = new Pen(Color.FromArgb(isError ? 130 : 90, accent), 1f)) g.DrawPath(pen, path);
            }
            using (var dot = new SolidBrush(accent))
                g.FillEllipse(dot, 13f, (size.Height - 6f) / 2f, 6f, 6f);
            DrawText(message, HudFontStyle.Ui, 12f, Theme.Text, new RectangleF(26f, 0f, size.Width - 38f, size.Height), StringAlignment.Near, true);
        }
    }
}
