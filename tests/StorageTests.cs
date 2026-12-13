using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Annex.Core;

static class StorageTests
{
    static string MakeHostId(string exePath) =>
        new HostInstallation(exePath, HostKind.Sunshine, new HostFileMetadata("Sunshine", "Sunshine", "2026.1.0", "1024:123456"), "browse").Id;

    public static void Run(Action<string, Action> check)
    {
        check("Config.Parse handles TOML display, presets, Windows strings, comments, and atomic fallback", delegate {
            string toml = "\uFEFF# Top header comment\r\n[display]\r\nwidth = 2_560 # inline width comment\r\nheight = 1600\r\nscale = 150\r\npresets = [\r\n  # handheld\r\n  \"1280x800 Deck\", # inline preset comment\r\n  '2560x1600', # literal preset\r\n  \"2560x1600 Duplicate\",\r\n  \"99x99\",\r\n]\r\n\r\n[[ignored_array_table]]\r\nwidth = 640\r\n\r\n[extra]\r\nflag = true\r\ninline = { a = 1, b = \"two\" }\r\nmulti = \"\"\"\r\nline 1\r\nline 2\"\"\"\r\n\r\n[apps]\r\nregistered = [\r\n  'C:\\Games\\Hades\\Hades.exe',\r\n  \"C:\\\\Users\\\\O'Brien\\\\\\u65E5\\u672C\\u8A9E.exe\",\r\n  'c:\\games\\hades\\hades.exe',\r\n]\r\n";
            Config cfg = Config.Parse(toml);
            Test.Assert(cfg.Display.Width == 2560 && cfg.Display.Height == 1600 && cfg.Display.Scale == 150, "wrong display: " + cfg.Display.Format());
            Test.Assert(cfg.Presets.Length == 2 && cfg.Presets[0].DisplayTag == "Deck" && cfg.Presets[1].DisplayTag == "16:10", "preset mismatch");
            Test.Assert(cfg.RegisteredApps.Length == 2 && cfg.RegisteredApps[0] == @"C:\Games\Hades\Hades.exe" && cfg.RegisteredApps[1] == "C:\\Users\\O'Brien\\\u65E5\u672C\u8A9E.exe", "apps mismatch");

            foreach (string bad in new[] { "[display]\nwidth = 100\nheight = 1080\n", "[display]\nwidth = 2560\n", "[display]\nwidth = \"wide\"\nheight = 1080\n", "[display]\nwidth = 2560\nheight = 1440\nscale = 50\n", "[display]\nwidth = 2560\nheight = 1440\nscale = -100\n", "[display]\nscale = \"big\"\n" }) {
                Config fb = Config.Parse(bad);
                Test.Assert(fb.Display.Width == 1920 && fb.Display.Height == 1080 && fb.Display.Scale == 0, "invalid display did not fall back");
            }
        });
        check("ConfigStore surgical updates preserve comments, enforce 16-app cap, and migrate legacy files", delegate {
            using (var root = Test.Temp("cfg-comments")) {
                string path = ConfigStore.FilePath(root);
                File.WriteAllText(path, "# Keep this header\r\n[display]\r\nwidth = 1920 # keep width note\r\nheight = 1080\r\nscale = 0\r\npresets = [\r\n  # My monitor\r\n  \"1920x1200\" # no trailing comma\r\n]\r\n\r\n[apps]\r\n# My games\r\nregistered = []\r\n", new UTF8Encoding(false));
                ConfigStore.SetDisplay(root, DisplaySettings.Parse("2560x1600x125"));
                Test.Assert(ConfigStore.AddPreset(root, 3440, 1440, "UW") && !ConfigStore.AddPreset(root, 3440, 1440, "Other"), "AddPreset dedupe failed");
                ConfigStore.RegisterApp(root, @"C:\Games\Celeste.exe");
                Test.Assert(ConfigStore.RegisterApp(root, @"C:\Users\O'Brien\Tool.exe").Length == 2, "expected 2 apps");
                string text = File.ReadAllText(path, Encoding.UTF8);
                foreach (string keep in new[] { "# Keep this header", "width = 2560 # keep width note", "# My monitor", "# no trailing comma", "# My games", "'C:\\Games\\Celeste.exe'" })
                    Test.Assert(text.Contains(keep), "missing preserved text: " + keep);
                Config reloaded = ConfigStore.Load(root);
                Test.Assert(reloaded.Display.Width == 2560 && reloaded.Display.Scale == 125 && reloaded.Presets.Length == 2 && reloaded.RegisteredApps.Length == 2, "reload mismatch");
            }
            using (var root = Test.Temp("cfg-cap")) {
                for (int i = 0; i < 16; i++) ConfigStore.RegisterApp(root, @"C:\Apps\app" + i + ".exe");
                Test.Assert(ConfigStore.RegisterApp(root, @"C:\Apps\APP0.EXE").Length == 16, "existing app failed at cap");
                Test.Assert(Test.Refused<IOException>(() => ConfigStore.RegisterApp(root, @"C:\Apps\app16.exe")), "17th app accepted");
            }
            using (var root = Test.Temp("cfg-migrate")) {
                File.WriteAllText(Path.Combine(root, "display.cfg"), "2560x1440x150", new UTF8Encoding(false));
                File.WriteAllText(Path.Combine(root, "resolutions.cfg"), "# old\r\n2560x1440 QHD\r\n3840x2160 4K\r\n", new UTF8Encoding(false));
                string appPath = @"C:\Games\Legacy\game.exe";
                File.WriteAllLines(Path.Combine(root, "child-apps.txt"), new[] { Convert.ToBase64String(Encoding.UTF8.GetBytes(appPath)) }, new UTF8Encoding(false));
                Config cfg = ConfigStore.Load(root);
                Test.Assert(cfg.Display.Width == 2560 && cfg.Display.Scale == 150 && cfg.Presets.Length == 2 && cfg.RegisteredApps.Length == 1 && cfg.RegisteredApps[0] == appPath, "legacy config not migrated");
                Test.Assert(File.Exists(ConfigStore.FilePath(root)) && !File.Exists(Path.Combine(root, "display.cfg")) && !File.Exists(Path.Combine(root, "resolutions.cfg")) && !File.Exists(Path.Combine(root, "child-apps.txt")), "legacy files not cleaned up");
            }
        });
        check("StateCodec round-trips all fields, skips unknown tags, and rejects corrupt payloads", delegate {
            string hostId = MakeHostId(@"C:\Program Files\Sunshine\sunshine.exe");
            var original = new StateData { Credential = new byte[] { 1, 2, 3, 4, 5 }, Backdrop = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A }, HostSelection = hostId };
            original.LaunchReceipts["0123456789abcdef"] = new HostLaunchReceipt(42, 987654321L, new string('a', 64));
            original.LaunchReceipts["fedcba9876543210"] = new HostLaunchReceipt(99, 123456789L, new string('b', 64));

            byte[] encoded = StateCodec.Encode(original);
            StateData decoded = StateCodec.Decode(encoded);
            Test.Assert(decoded.Credential.SequenceEqual(original.Credential) && decoded.Backdrop.SequenceEqual(original.Backdrop) && decoded.HostSelection == hostId && decoded.LaunchReceipts.Count == 2 && decoded.GetReceipt("0123456789abcdef").ProcessId == 42, "state round-trip mismatch");

            byte[] withUnknown;
            using (var ms = new MemoryStream()) using (var w = new BinaryWriter(ms, Encoding.UTF8, true)) {
                w.Write(encoded); w.Write((byte)99); w.Write(4); w.Write(new byte[] { 0xDE, 0xAD, 0xBE, 0xEF }); w.Flush(); withUnknown = ms.ToArray();
            }
            StateData fwd = StateCodec.Decode(withUnknown);
            Test.Assert(fwd.HostSelection == hostId && fwd.Credential.Length == 5, "unknown tag broke decoding");

            byte[] badMagic = (byte[])encoded.Clone(); badMagic[0] = (byte)'X';
            byte[] badVer = (byte[])encoded.Clone(); badVer[4] = 99;
            foreach (byte[] bad in new[] { Array.Empty<byte>(), new byte[] { 1, 2, 3 }, badMagic, badVer, encoded.Take(encoded.Length - 3).ToArray() }) {
                StateData empty = StateCodec.Decode(bad);
                Test.Assert(empty.Credential == null && empty.Backdrop == null && empty.HostSelection == null && empty.LaunchReceipts.Count == 0, "corrupt state accepted");
            }
        });
        check("StateStore ClearCredential preserves fields, fails on read-only, and migrates legacy files", delegate {
            using (var root = Test.Temp("state-cred")) {
                string hostId = MakeHostId(Path.Combine(root, "sunshine.exe"));
                StateStore.SetCredential(root, new byte[] { 10, 20, 30 });
                StateStore.SetBackdrop(root, new byte[] { 0x89, 0x50, 0x4E, 0x47 });
                StateStore.SetHostSelection(root, hostId);
                string path = StateStore.FilePath(root);
                File.SetAttributes(path, FileAttributes.ReadOnly);
                Test.Assert(Test.Refused<UnauthorizedAccessException>(() => StateStore.ClearCredential(root)) && StateStore.HasCredential(root), "read-only ClearCredential silently succeeded");
                File.SetAttributes(path, FileAttributes.Normal);
                StateStore.ClearCredential(root);
                StateData after = StateStore.Load(root);
                Test.Assert(after.Credential == null && after.Backdrop.Length == 4 && after.HostSelection == hostId, "ClearCredential erased other fields");
            }
            using (var root = Test.Temp("state-migrate")) {
                string legacyReceipts = Path.Combine(root, "legacy-receipts"); Directory.CreateDirectory(legacyReceipts);
                string prevLegacy = StateStore.LegacyReceiptRoot; StateStore.LegacyReceiptRoot = legacyReceipts;
                try {
                    byte[] credBytes = { 9, 8, 7, 6 }, pngBytes = { 0x89, 0x50, 0x4E, 0x47, 1, 2 };
                    string hostId = MakeHostId(Path.Combine(root, "sunshine.exe")), key = "a1b2c3d4e5f60708", idHex = new string('c', 64);
                    File.WriteAllBytes(Path.Combine(root, "cred.bin"), credBytes);
                    File.WriteAllBytes(Path.Combine(root, "stage-backdrop.png"), pngBytes);
                    File.WriteAllText(Path.Combine(root, "host-selection.txt"), hostId, new UTF8Encoding(false));
                    string legacyReceipt = Path.Combine(legacyReceipts, "launch-" + key + ".txt");
                    File.WriteAllText(legacyReceipt, "512|777777|" + idHex, new UTF8Encoding(false));

                    StateData loaded = StateStore.Load(root);
                    Test.Assert(loaded.Credential.SequenceEqual(credBytes) && loaded.Backdrop.SequenceEqual(pngBytes) && loaded.HostSelection == hostId, "legacy state not migrated");
                    Test.Assert(File.Exists(StateStore.FilePath(root)) && !File.Exists(Path.Combine(root, "cred.bin")) && !File.Exists(Path.Combine(root, "stage-backdrop.png")) && !File.Exists(Path.Combine(root, "host-selection.txt")), "legacy files kept");
                    HostLaunchReceipt receipt = StateStore.GetLaunchReceipt(root, key);
                    Test.Assert(receipt != null && receipt.ProcessId == 512 && receipt.StartTimeUtcTicks == 777777 && receipt.ProfileIdentity == idHex && !File.Exists(legacyReceipt), "legacy receipt not migrated");
                } finally { StateStore.LegacyReceiptRoot = prevLegacy; }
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
                    Task.Run(() => { for (int i = 0; i < 8; i++) ConfigStore.SetDisplay(root, DisplaySettings.Parse((1600 + i * 16) + "x900")); }),
                    Task.Run(() => { for (int i = 0; i < 6; i++) ConfigStore.AddPreset(root, 1200 + i * 100, 800); }),
                    Task.Run(() => { for (int i = 0; i < 6; i++) ConfigStore.RegisterApp(root, @"C:\Games\App" + i + ".exe"); }));
                Config c = ConfigStore.Load(root);
                Test.Assert(c.Display.Width == 1600 + 7 * 16 && c.Presets.Length == 9 && c.RegisteredApps.Length == 6, "lost concurrent config write");
            }
        });
    }
}
