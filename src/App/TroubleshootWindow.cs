using System;
using System.ComponentModel;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using Annex.Core;
using Annex.Hud;

namespace Annex.App
{
    sealed class TroubleshootWindow : Form
    {
        static readonly (string Name, string Headline, Check[] Items)[] Topics = {
            ("Connection", "Black screen or frozen picture?", new[] { Check.Viewer, Check.Sessions, Check.RemoteDesktop }),
            ("Apps", "App and game input issues", new[] { Check.Helper, Check.Startup, Check.Folder, Check.GameInput }),
            ("Performance", "Slow or paused graphics?", new[] { Check.Graphics, Check.FrameInterval, Check.Background, Check.DisplayDriver })
        };

        static string NameOf(Check check) => check switch {
            Check.Viewer => "Desktop connection",
            Check.GameInput => "Game input permissions",
            Check.Helper => "Desktop helper",
            Check.Startup => "Helper at sign-in",
            Check.Folder => "Installation folder",
            Check.Sessions => "Windows child sessions",
            Check.RemoteDesktop => "Remote Desktop",
            Check.Graphics => "Hardware graphics policy",
            Check.FrameInterval => "Frame interval",
            Check.Background => "Rendering while minimized",
            Check.DisplayDriver => "Display driver restriction",
            _ => throw new ArgumentOutOfRangeException(nameof(check))
        };

        static (string Button, string Details) Fix(Check check) => check switch {
            Check.GameInput => ("Protect", "Allow the selected streaming host to run as administrator. Only administrators can edit its Annex profile. Verify that you trust all paired devices and client commands first. Stop the host before applying, then start it again."),
            Check.Sessions => ("Enable", "Allow Windows to create a second desktop on this computer."),
            Check.RemoteDesktop => ("Enable", "Allow Remote Desktop connections to this computer. Existing firewall rules stay unchanged. If they permit inbound access, other computers may be able to connect."),
            Check.Startup => ("Register", "Replace the Annex helper startup entry for your account. Windows will start this folder’s helper at sign-in."),
            Check.Folder => ("Use this folder", "Record this Annex folder for your account. This does not change the sign-in command."),
            Check.Graphics => ("Enable", "Set Windows to prefer hardware graphics for all Remote Desktop sessions on this computer. The policy alone cannot tell whether an app is using the GPU."),
            Check.FrameInterval => ("Set to 8 ms", "Set an 8 ms frame interval for remote desktops on this computer. This can increase CPU and GPU usage."),
            Check.Background => ("Enable", "Keep remote desktops rendering when minimized for your Windows account. This may increase background power use."),
            _ => throw new ArgumentOutOfRangeException(nameof(check))
        };

        readonly Troubleshooting checks;
        readonly Func<uint> attached;
        readonly AnnexButton[] tabs = new AnnexButton[Topics.Length];
        readonly (Label Name, Label Status, AnnexButton Action)[] rows = new (Label, Label, AnnexButton)[4];
        readonly Label title, hint, message;
        readonly AnnexButton refresh, copy;
        readonly Font body = new Font("Segoe UI", 10f), heading = new Font("Segoe UI Semibold", 15f);
        readonly float scale;
        Finding[] results = Array.Empty<Finding>();
        uint scannedChild;
        int topic;
        bool busy, applying;
        public uint ReconnectTarget { get; private set; }

        public TroubleshootWindow(Troubleshooting diagnostics, Func<uint> currentChild)
        {
            checks = diagnostics;
            attached = currentChild;
            Text = "Troubleshoot";
            Font = body;
            ForeColor = Theme.Text;
            BackColor = Theme.Background;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterParent;
            MaximizeBox = MinimizeBox = ShowInTaskbar = false;
            AutoScaleMode = AutoScaleMode.None;
            scale = Theme.Scale(this);
            ClientSize = new Size(Px(564), Px(432));
            Theme.DarkChrome(this);
            for (int i = 0; i < tabs.Length; i++) {
                int index = i;
                tabs[i] = Button(Topics[i].Name, 22 + i * 174, 18, 170, () => { topic = index; Render(); });
            }
            title = LabelAt(26, 72, 512, 35);
            title.Font = heading;
            hint = LabelAt(26, 109, 514, 44);
            hint.ForeColor = Theme.Muted;
            for (int i = 0; i < rows.Length; i++) {
                int index = i, y = 157 + i * 48;
                rows[i] = (LabelAt(26, y, 222, 38), LabelAt(250, y, 148, 38),
                    Button("", 402, y, 136, () => ActivateRow(index)));
            }
            message = LabelAt(24, 369, 204, 40);
            copy = Button("Copy diagnostics", 232, 370, 160, CopyReport);
            refresh = Button("Check again", 398, 370, 140, () => _ = Scan());
            refresh.Kind = ButtonKind.Secondary;
            Render();
            Shown += async delegate { await Scan(); };
            FormClosing += (_, e) => { if (applying && e.CloseReason == CloseReason.UserClosing) e.Cancel = true; };
        }

        int Px(int value) => Theme.Px(value, scale);

        Label LabelAt(int x, int y, int w, int h)
        {
            var label = new Label { TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = false, UseMnemonic = false };
            label.SetBounds(Px(x), Px(y), Px(w), Px(h));
            Controls.Add(label);
            return label;
        }

        AnnexButton Button(string text, int x, int y, int w, Action action)
        {
            var button = new AnnexButton { Text = text, Kind = ButtonKind.Ghost, UseMnemonic = false };
            button.SetBounds(Px(x), Px(y), Px(w), Px(38));
            button.Click += delegate { action(); };
            Controls.Add(button);
            return button;
        }

        static bool NeedsAttention(Finding f) => f is Finding.Unknown || f is Finding.Issue || f is Finding.Change c && !c.Optional;

        Finding Result(Check check) => results.FirstOrDefault(f => f.Check == check);

        void Render()
        {
            var page = Topics[topic];
            for (int i = 0; i < tabs.Length; i++) {
                var tab = Topics[i];
                tabs[i].Kind = i == topic ? ButtonKind.Secondary : ButtonKind.Ghost;
                int count = tab.Items.Count(c => NeedsAttention(Result(c)));
                tabs[i].Text = count == 0 ? tab.Name : tab.Name + " (" + count + ")";
            }
            title.Text = page.Headline;
            hint.Text = topic switch {
                0 when Result(Check.Viewer) is Finding.Ready => "Reconnect to refresh the picture. Your desktop stays signed in.",
                0 => "Check Windows settings below, then attach from the main window.",
                1 when Result(Check.Helper) is Finding.Ready => "If a taskbar shortcut fails, try Open app in the Annex toolbar.",
                1 => "Check helper startup and the installation folder before trying again.",
                _ => "Defaults can work well. Try one change at a time."
            };
            for (int i = 0; i < rows.Length; i++) {
                var row = rows[i];
                bool visible = i < page.Items.Length;
                row.Name.Visible = row.Status.Visible = visible;
                if (!visible) { row.Action.Visible = false; continue; }
                Check key = page.Items[i];
                Finding f = Result(key);
                row.Name.Text = NameOf(key);
                row.Status.Text = f?.Status ?? "Checking…";
                row.Status.ForeColor = NeedsAttention(f) ? Theme.Warn : f is Finding.Ready ? Theme.Good : Theme.Muted;
                row.Action.Text = f switch {
                    Finding.Ready _ when key == Check.Viewer => "Reconnect",
                    Finding.Change _ => Fix(key).Button,
                    Finding.Issue _ when key == Check.Helper => "How to start",
                    Finding.Unknown _ or Finding.Issue _ => "Details",
                    _ => ""
                };
                row.Action.AccessibleName = row.Action.Text + " " + row.Name.Text;
                row.Action.Visible = row.Action.Text.Length != 0;
                row.Action.Enabled = !busy;
                row.Action.Kind = key == Check.Viewer ? ButtonKind.Primary : ButtonKind.Secondary;
            }
            refresh.Enabled = !busy;
            copy.Enabled = !busy && results.Length > 0;
        }

        void Notice(string text, Color color)
        {
            message.Text = text;
            message.ForeColor = color;
        }

        async Task Scan(Finding.Change change = null)
        {
            if (busy) return;
            busy = true;
            applying = change != null;
            Notice(applying ? "Applying…" : "Checking…", Theme.Muted);
            Render();
            try {
                if (applying) await Task.Run(() => checks.Apply(change));
                if (IsDisposed) return;
                uint id = attached();
                Finding[] snapshot = await Task.Run(() => checks.Inspect(id));
                if (IsDisposed) return;
                if (id != attached()) {
                    results = Array.Empty<Finding>();
                    Notice("Desktop changed. Retry.", Theme.Warn);
                    return;
                }
                scannedChild = id;
                results = snapshot;
                int count = results.Count(NeedsAttention);
                if (change != null && Result(change.Check) is Finding.Ready) Notice(change.Check == Check.GameInput ? "Start host to apply" : "Change verified", Theme.Good);
                else if (count > 0) Notice(count == 1 ? "1 issue found" : count + " issues found", Theme.Warn);
                else Notice("Checks complete", Theme.Muted);
            } catch (Exception ex) {
                if (IsDisposed) return;
                Notice("Check again", Theme.Warn);
                bool canceled = ex is Win32Exception win && win.NativeErrorCode == 1223;
                if (!canceled) AnnexDialog.Tell(this, "Couldn’t finish", ex.Message, true);
            } finally {
                applying = busy = false;
                if (!IsDisposed) Render();
            }
        }

        async void ActivateRow(int index)
        {
            if (busy || index >= Topics[topic].Items.Length) return;
            Check key = Topics[topic].Items[index];
            switch (Result(key)) {
                case Finding.Ready _ when key == Check.Viewer:
                    if (scannedChild == 0 || scannedChild != attached()) { await Scan(); return; }
                    ReconnectTarget = scannedChild;
                    DialogResult = DialogResult.OK;
                    break;
                case Finding.Issue issue: AnnexDialog.Tell(this, NameOf(key), issue.Guidance, false); break;
                case Finding.Unknown unknown: AnnexDialog.Tell(this, NameOf(key), unknown.Reason, true); break;
                case Finding.Change change:
                    var fix = Fix(key);
                    string details = fix.Details;
                    if (key == Check.Folder || key == Check.Startup) details += "\n\n" + Application.StartupPath;
                    if (change.Admin) details += "\n\nRequires administrator rights.";
                    if (AnnexDialog.Ask(this, NameOf(key), details, fix.Button, "Cancel", false)) await Scan(change);
                    break;
            }
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData != Keys.Escape) return base.ProcessCmdKey(ref msg, keyData);
            if (!applying) Close();
            return true;
        }

        void CopyReport()
        {
            try { Clipboard.SetText(Troubleshooting.Report(results)); Notice("Diagnostics copied", Theme.Good); }
            catch (Exception ex) { AnnexDialog.Tell(this, "Couldn’t copy diagnostics", ex.Message, true); }
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing) { body.Dispose(); heading.Dispose(); }
        }
    }
}
