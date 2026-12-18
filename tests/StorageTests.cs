using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Annex.Core;

static class StorageTests
{
    static string MakeHostId(string exePath) =>
        new HostInstallation(exePath, HostKind.Sunshine, new HostFileMetadata("Sunshine", "Sunshine", "2026.1.0", "1024:123456"), "browse").Id;

    public static void Run(Action<string, Action> check)
    {
        check("Auto-start desktop defaults on and persists independently of display edits", delegate {
            using (var root = Test.Temp("auto-start-desktop")) {
                string path = ConfigStore.FilePath(root);
                File.WriteAllText(path, "[display]\nwidth=1280\nheight=800\nscale=100\n# keep me");
                Test.Assert(ConfigStore.Read(root).AutoStartDesktop, "missing key should default to true");
                ConfigStore.SetAutoStartDesktop(root, false);
                ConfigStore.SetDisplay(root, new DisplaySettings(1920, 1080, 125));
                Test.Assert(!ConfigStore.Read(root).AutoStartDesktop && File.ReadAllText(path).Contains("# keep me"), "lost preference or comment");
                ConfigStore.SetAutoStartDesktop(root, true);
                Test.Assert(ConfigStore.Read(root).AutoStartDesktop, "could not re-enable");
                Test.Assert(Test.Refused<InvalidDataException>(() => Config.Parse("[launcher]\nauto_start_desktop='false'")), "accepted a string");
            }
        });

        check("Unknown TOML names reject the edit and identify the key or table", delegate {
            foreach (var (text, name) in new[] {
                ("[launcher]\nother_flag = false", "launcher.other_flag"),
                ("\"display\".Width = 640", "display.Width"),
                ("[apps]\nextra.path = 1", "apps.extra.path"),
                ("typo = true", "typo"),
                ("[extra]", "extra"),
                ("[display.options]", "display.options"),
                ("[[display]]", "display")
            }) {
                try { Config.Parse(text); }
                catch (InvalidDataException ex) {
                    Test.Assert(ex.Message.Contains(name), "missing " + name + " in " + ex.Message);
                    continue;
                }
                throw new Exception("accepted unknown name: " + name);
            }
            using (var root = Test.Temp("unknown-key"))
            using (var monitor = new ConfigMonitor(root)) {
                string path = ConfigStore.EnsureFile(root);
                ConfigStore.SetAutoStartDesktop(root, false);
                monitor.Reload();
                string invalid = Config.Default().Format() + "\n[streaming]\nadress = 'lan'\n";
                File.WriteAllText(path, invalid);
                monitor.Reload();
                Test.Assert(monitor.LastError?.Contains("streaming.adress") == true && !monitor.Current.AutoStartDesktop, "invalid reload replaced settings");
                Test.Assert(Test.Refused<InvalidDataException>(() => ConfigStore.SetAutoStartDesktop(root, true)), "edited invalid file");
                Test.Assert(Test.Refused<InvalidDataException>(() => ConfigStore.RegisterApp(root, @"C:\Apps\Tool.exe")), "app edit bypassed validation");
                Test.Assert(File.ReadAllText(path) == invalid, "invalid source changed");
            }
        });
        check("Config.Parse handles TOML display, presets, Windows strings, comments, and invalid dimensions", delegate {
            string toml = "\uFEFF# Top header comment\r\n[display]\r\nwidth = 2_560 # inline width comment\r\nheight = 1600\r\nscale = 150\r\npresets = [\r\n  # handheld\r\n  \"1280x800x100 Deck\", # inline preset comment\r\n  '2560x1600xAuto', # literal preset\r\n  \"2560x1600xAuto Duplicate\",\r\n]\r\n\r\n[apps]\r\nregistered = [\r\n  'C:\\Games\\Hades\\Hades.exe',\r\n  \"C:\\\\Users\\\\O'Brien\\\\\\u65E5\\u672C\\u8A9E.exe\",\r\n  'c:\\games\\hades\\hades.exe',\r\n]\r\n";
            Config cfg = Config.Parse(toml);
            Test.Assert(cfg.Display.Width == 2560 && cfg.Display.Height == 1600 && cfg.Display.Scale == 150, "wrong display: " + cfg.Display.Format());
            Test.Assert(cfg.Presets.Length == 2 && cfg.Presets[0].DisplayTag == "Deck" && cfg.Presets[1].DisplayTag == "16:10", "preset mismatch");
            Test.Assert(cfg.RegisteredApps.Length == 2 && cfg.RegisteredApps[0] == @"C:\Games\Hades\Hades.exe" && cfg.RegisteredApps[1] == "C:\\Users\\O'Brien\\\u65E5\u672C\u8A9E.exe", "apps mismatch");

            foreach (string bad in new[] { "[display]\nwidth = 100\nheight = 1080\n", "[display]\nwidth = 2560\n", "[display]\nwidth = \"wide\"\nheight = 1080\n", "[display]\nwidth = 2560\nheight = 1440\nscale = 50\n", "[display]\nwidth = 2560\nheight = 1440\nscale = -100\n", "[display]\nscale = \"big\"\n" }) {
                Test.Assert(Test.Refused<InvalidDataException>(() => Config.Parse(bad)), "invalid display accepted");
            }
        });
        check("Scale is explicit and Auto round trips without a numeric sentinel", delegate {
            foreach (string invalid in new[] { "scale = 0", "scale = \"0\"", "presets = ['1280x800x0']", "presets = ['1280x800']" })
                Test.Assert(Test.Refused<InvalidDataException>(() => Config.Parse("[display]\nwidth=1280\nheight=800\n" + (invalid.StartsWith("presets", StringComparison.Ordinal) ? "scale=100\n" : "") + invalid)), "accepted " + invalid);
            Config cfg = Config.Parse("[display]\nwidth=1280\nheight=800\nscale=\"auto\"\npresets=['1280x800xAuto','1280x800x150 HD','1280x800x150 Duplicate']");
            Test.Assert(cfg.Format().Contains("scale = \"auto\"") && cfg.Format().Contains("1280x800xAuto"), "Auto serialized as a number");
            using (var root = Test.Temp("scaled-presets")) {
                File.WriteAllText(ConfigStore.FilePath(root), cfg.Format());
                ResolutionPreset[] presets = ConfigStore.Read(root).Presets;
                Test.Assert(presets.Length == 2 && presets[1].Tag == "HD", "deduplication failed");
                foreach (int i in new[] { 1, 0 }) {
                    ResolutionPreset p = presets[i];
                    ConfigStore.SetDisplay(root, new DisplaySettings(p.Width, p.Height, p.Scale));
                    Test.Assert(ConfigStore.Read(root).Display.Scale == (i == 0 ? DisplaySettings.AutoScale : 150), "wrong persisted scale");
                }
            }
        });
        check("Live config survives replace, invalid edits and self writes", delegate {
            using (var root = Test.Temp("display-live"))
            using (var monitor = new ConfigMonitor(root)) {
                int menus = 0, changes = 0, errors = 0;
                monitor.DisplayChanged += _ => changes++;
                monitor.PresetsChanged += _ => menus++;
                monitor.Invalid += _ => errors++;
                void Await(Func<bool> ready)
                {
                    Test.Assert(SpinWait.SpinUntil(() => { monitor.Tick(); return ready(); }, 3000), "watcher timeout: " + monitor.LastError);
                }
                string path = ConfigStore.FilePath(root);
                const string source = "[display]\nwidth = 1280\nheight = 800\nscale = 100\npresets = ['1280x800x100 Test']\n";
                File.WriteAllText(path, source);
                Await(() => changes == 1 && menus == 1);
                File.WriteAllText(path, source.Replace("Test", "New"));
                Await(() => menus == 2);
                Test.Assert(changes == 1, "renaming a preset resized the session");
                File.WriteAllText(path, source.Replace("scale = 100", "scale = 0"));
                Await(() => errors == 1);
                Test.Assert(monitor.Current.Display.Scale == 100 && changes == 1, "invalid file changed display");
                ConfigStore.RegisterApp(root, @"C:\Games\Tool.exe");
                Test.Assert(ConfigStore.LoadRegisteredApps(root).Single() == @"C:\Games\Tool.exe", "display error hid registered apps");
                Test.Assert(File.ReadAllText(path).Contains("scale = 0"), "app edit rewrote invalid display");
                File.WriteAllText(path, "");
                Await(() => errors == 2);
                File.WriteAllText(path + ".tmp", source.Replace("scale = 100", "scale = \"auto\""));
                File.Replace(path + ".tmp", path, null);
                Await(() => changes == 2);
                Test.Assert(monitor.Current.Display.Scale == DisplaySettings.AutoScale, "atomic replacement ignored");
                ConfigStore.SetDisplay(root, DisplaySettings.Parse("1920x1080x125"));
                monitor.Reload();
                monitor.Reload();
                Test.Assert(changes == 3 && monitor.Current.Display.Scale == 125, "repeated reload applied twice");
                File.WriteAllText(path, source);
                File.WriteAllText(path, source.Replace("width = 1280", "width = 1440"));
                Await(() => changes == 4);
                Test.Assert(monitor.Current.Display.Width == 1440, "stale save applied");
            }
        });
        check("ConfigStore surgical updates preserve comments and enforce 16-app cap", delegate {
            using (var root = Test.Temp("cfg-comments")) {
                string path = ConfigStore.FilePath(root);
                File.WriteAllText(path, "# Keep this header\r\n[display]\r\nwidth = 1920 # keep width note\r\nheight = 1080\r\nscale = 100\r\npresets = [\r\n  # My monitor\r\n  \"1920x1200x100\" # no trailing comma\r\n]\r\n\r\n[apps]\r\n# My games\r\nregistered = []\r\n", new UTF8Encoding(false));
                ConfigStore.SetDisplay(root, DisplaySettings.Parse("2560x1600x125"));
                Test.Assert(ConfigStore.AddPreset(root, 3440, 1440, 125, "UW") && !ConfigStore.AddPreset(root, 3440, 1440, 125, "Other"), "AddPreset dedupe failed");
                ConfigStore.RegisterApp(root, @"C:\Games\Celeste.exe");
                Test.Assert(ConfigStore.RegisterApp(root, @"C:\Users\O'Brien\Tool.exe").Length == 2, "expected 2 apps");
                string text = File.ReadAllText(path, Encoding.UTF8);
                foreach (string keep in new[] { "# Keep this header", "width = 2560 # keep width note", "# My monitor", "# no trailing comma", "# My games", "'C:\\Games\\Celeste.exe'" })
                    Test.Assert(text.Contains(keep), "missing preserved text: " + keep);
                Config reloaded = ConfigStore.Read(root);
                Test.Assert(reloaded.Display.Width == 2560 && reloaded.Display.Scale == 125 && reloaded.Presets.Length == 2 && reloaded.RegisteredApps.Length == 2, "reload mismatch");
            }
            using (var root = Test.Temp("cfg-cap")) {
                for (int i = 0; i < 16; i++) ConfigStore.RegisterApp(root, @"C:\Apps\app" + i + ".exe");
                Test.Assert(ConfigStore.RegisterApp(root, @"C:\Apps\APP0.EXE").Length == 16, "existing app failed at cap");
                Test.Assert(Test.Refused<IOException>(() => ConfigStore.RegisterApp(root, @"C:\Apps\app16.exe")), "17th app accepted");
            }
        });
        check("ConfigStore refuses malformed TOML without overwriting the source", delegate {
            using (var root = Test.Temp("cfg-invalid")) {
                foreach (string text in new[] { "[display]\nwidth = 800\nwidth = 900\n", "[apps]\nregistered = ['unfinished'\n" }) {
                    string path = ConfigStore.FilePath(root);
                    File.WriteAllText(path, text);
                    Test.Assert(Test.Refused<InvalidDataException>(() => ConfigStore.SetDisplay(root, DisplaySettings.Parse("1280x800x100"))), "invalid document edited");
                    Test.Assert(File.ReadAllText(path) == text, "invalid source changed");
                }
            }
        });
        check("ConfigStore edits dotted and quoted keys without rewriting unrelated TOML", delegate {
            using (var root = Test.Temp("cfg-spans")) {
                string path = ConfigStore.FilePath(root);
                const string before = "# \U0001F3A3\n\"display\".width = 1_920 # width\ndisplay.height = 1080\ndisplay.scale = 150\n[streaming]\ncustom_host = '#[]'\n[apps]\nregistered = [\n    # keep\n    'a#b.exe' # first\n]\n";
                File.WriteAllText(path, before);
                ConfigStore.SetDisplay(root, DisplaySettings.Parse("1280x800x100"));
                ConfigStore.RegisterApp(root, @"C:\Games\Tool.exe");
                string expected = before.Replace("1_920", "1280").Replace("1080", "800").Replace("150", "100")
                    .Replace(" # first\n", ", # first\n    'C:\\Games\\Tool.exe',\n");
                Test.Assert(File.ReadAllText(path) == expected, "unexpected edit: " + File.ReadAllText(path));
            }
        });
        check("StateCodec protects setup data and refuses corrupt or unsupported files", delegate {
            string hostId = MakeHostId(@"C:\Program Files\Sunshine\sunshine.exe");
            var original = new StateData { Credential = new byte[] { 1, 2, 3, 4, 5 }, Backdrop = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A }, HostSelection = hostId };
            original.LaunchReceipts["0123456789abcdef"] = new HostLaunchReceipt(42, 987654321L, new string('a', 64));
            original.LaunchReceipts["fedcba9876543210"] = new HostLaunchReceipt(99, 123456789L, new string('b', 64));

            byte[] encoded = StateCodec.Encode(original);
            StateData decoded = StateCodec.Decode(encoded);
            Test.Assert(decoded.Credential.SequenceEqual(original.Credential) && decoded.Backdrop.SequenceEqual(original.Backdrop) && decoded.HostSelection == hostId && decoded.LaunchReceipts.Count == 2 && decoded.GetReceipt("0123456789abcdef").ProcessId == 42, "state round-trip mismatch");

            byte[] badVersion = (byte[])encoded.Clone(); badVersion[4] = 99;
            byte[] bitFlip = (byte[])encoded.Clone(); bitFlip[14] ^= 1;
            using var root = Test.Temp("strict");
            Test.Assert(Test.Refused<FileNotFoundException>(() => StateStore.Update(root, data => data.Setup = null, required: true))
                && !File.Exists(StateStore.FilePath(root)), "restore recreated a missing file");
            foreach (byte[] bad in new[] { Array.Empty<byte>(), bitFlip, encoded.Take(encoded.Length - 3).ToArray(), new byte[StateCodec.MaxFileBytes + 1], badVersion }) {
                File.WriteAllBytes(StateStore.FilePath(root), bad);
                void Write() => StateStore.SetBackdrop(root, new byte[] { 1 });
                Test.Assert(bad == badVersion ? Test.Refused<NotSupportedException>(Write) : Test.Refused<InvalidDataException>(Write), "damaged state overwritten");
                Test.Assert(File.ReadAllBytes(StateStore.FilePath(root)).SequenceEqual(bad), "failed write changed state");
            }
        });
        check("StateStore ClearCredential preserves fields and fails on read-only", delegate {
            using (var root = Test.Temp("state-cred")) {
                string hostId = MakeHostId(Path.Combine(root, "sunshine.exe"));
                StateStore.Update(root, state => state.Setup = new SetupSnapshot {
                    Background = new SettingSnapshot<int?>(null, 2), Sessions = new SettingSnapshot<bool>(false, true),
                    RemoteDesktop = new SettingSnapshot<int?>(0, 0)
                });
                StateStore.SetCredential(root, new byte[] { 10, 20, 30 });
                StateStore.SetBackdrop(root, new byte[] { 0x89, 0x50, 0x4E, 0x47 });
                StateStore.SetHostSelection(root, hostId);
                string path = StateStore.FilePath(root);
                File.SetAttributes(path, FileAttributes.ReadOnly);
                Test.Assert(Test.Refused<UnauthorizedAccessException>(() => StateStore.ClearCredential(root)) && StateStore.HasCredential(root), "read-only ClearCredential silently succeeded");
                File.SetAttributes(path, FileAttributes.Normal);
                StateStore.ClearCredential(root);
                StateData after = StateStore.Load(root);
                Test.Assert(after.Setup.Graphics == null && after.Setup.Background.Original == null && after.Setup.RemoteDesktop.Original == 0
                    && after.Setup.Sessions.ShouldRestore(true) && after.Setup.Background.ShouldRestore(2) && !after.Setup.Background.ShouldRestore(3), "lost snapshot or later edit");
                Test.Assert(after.Credential == null && after.Backdrop.Length == 4 && after.HostSelection == hostId, "ClearCredential erased other fields");
            }
        });
        check("Concurrent updates to StateStore and ConfigStore preserve all fields without lost writes", delegate {
            using (var root = Test.Temp("store-concurrent")) {
                string hostId = MakeHostId(Path.Combine(root, "sunshine.exe")), idHex = new string('d', 64);
                Task.WaitAll(
                    Task.Run(() => { for (int i = 0; i < 12; i++) StateStore.SetCredential(root, new byte[] { 1, (byte)(i + 1) }); }),
                    Task.Run(() => { for (int i = 0; i < 12; i++) StateStore.SetBackdrop(root, new byte[] { 2, (byte)(i + 1) }); }),
                    Task.Run(() => { for (int i = 0; i < 12; i++) StateStore.SetHostSelection(root, i % 2 == 0 ? HostSelection.NoneId : hostId); }),
                    Task.Run(() => { for (int i = 0; i < 12; i++) StateStore.SetLaunchReceipt(root, "key" + (i % 4), new HostLaunchReceipt(100 + i, 5000 + i, idHex)); }));
                StateData s = StateStore.Load(root);
                Test.Assert(s.Credential[1] == 12 && s.Backdrop[1] == 12 && s.HostSelection == hostId && s.LaunchReceipts.Count == 4, "lost concurrent state write");

                Task.WaitAll(
                    Task.Run(() => { for (int i = 0; i < 8; i++) ConfigStore.SetDisplay(root, DisplaySettings.Parse((1600 + i * 16) + "x900x100")); }),
                    Task.Run(() => { for (int i = 0; i < 6; i++) ConfigStore.AddPreset(root, 1200 + i * 100, 800, 100); }),
                    Task.Run(() => { for (int i = 0; i < 6; i++) ConfigStore.RegisterApp(root, @"C:\Games\App" + i + ".exe"); }));
                Config c = ConfigStore.Read(root);
                Test.Assert(c.Display.Width == 1600 + 7 * 16 && c.Presets.Length == 9 && c.RegisteredApps.Length == 6, "lost concurrent config write");
            }
        });
    }
}
