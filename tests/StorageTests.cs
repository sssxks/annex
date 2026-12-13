using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Annex.Core;

static class StorageTests
{
    static void Assert(bool condition, string message) { if (!condition) throw new Exception(message); }

    static string TempDir(string tag)
    {
        string dir = Path.Combine(Path.GetTempPath(), "annex-" + tag + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    static string MakeHostId(string exePath)
    {
        var inst = new HostInstallation(exePath, HostKind.Sunshine,
            new HostFileMetadata("Sunshine", "Sunshine", "2026.1.0", "1024:123456"), "browse");
        return inst.Id;
    }

    public static void Run(Action<string, Action> check)
    {
        check("Config.Parse handles TOML display, presets, Windows literal/basic strings, comments, and unknown sections", delegate {
            string toml = "\uFEFF" +
                "# Top header comment\r\n" +
                "[display]\r\n" +
                "width = 2_560 # inline width comment\r\n" +
                "height = 1600\r\n" +
                "scale = 150\r\n" +
                "presets = [\r\n" +
                "  # handheld\r\n" +
                "  \"1280x800 Deck\", # inline preset comment\r\n" +
                "  '2560x1600', # literal preset\r\n" +
                "  \"2560x1600 Duplicate\",\r\n" +
                "  \"99x99\",\r\n" +
                "]\r\n" +
                "\r\n" +
                "[[ignored_array_table]]\r\n" +
                "width = 640\r\n" +
                "\r\n" +
                "[extra]\r\n" +
                "flag = true\r\n" +
                "inline = { a = 1, b = \"two\" }\r\n" +
                "multi = \"\"\"\r\nline 1\r\nline 2\"\"\"\r\n" +
                "\r\n" +
                "[apps]\r\n" +
                "registered = [\r\n" +
                "  'C:\\Games\\Hades\\Hades.exe',\r\n" +
                "  \"C:\\\\Users\\\\O'Brien\\\\\\u65E5\\u672C\\u8A9E.exe\",\r\n" +
                "  'c:\\games\\hades\\hades.exe',\r\n" +
                "]\r\n";

            Config cfg = Config.Parse(toml);
            Assert(cfg.Display.Width == 2560 && cfg.Display.Height == 1600 && cfg.Display.Scale == 150,
                "wrong display: " + cfg.Display.Format());
            Assert(cfg.Presets.Length == 2, "expected 2 unique presets, got " + cfg.Presets.Length);
            Assert(cfg.Presets[0].Width == 1280 && cfg.Presets[0].Height == 800 && cfg.Presets[0].DisplayTag == "Deck",
                "preset 0 mismatch");
            Assert(cfg.Presets[1].Width == 2560 && cfg.Presets[1].Height == 1600 && cfg.Presets[1].DisplayTag == "16:10",
                "preset 1 mismatch");
            Assert(cfg.RegisteredApps.Length == 2, "expected 2 deduped apps, got " + cfg.RegisteredApps.Length);
            Assert(cfg.RegisteredApps[0] == @"C:\Games\Hades\Hades.exe", "literal path mismatch: " + cfg.RegisteredApps[0]);
            Assert(cfg.RegisteredApps[1] == "C:\\Users\\O'Brien\\\u65E5\u672C\u8A9E.exe", "escaped path mismatch: " + cfg.RegisteredApps[1]);
        });

        check("Config.Parse falls back atomically on invalid display dimensions, types, or scale", delegate {
            foreach (string bad in new[] {
                "[display]\nwidth = 100\nheight = 1080\n",
                "[display]\nwidth = 2560\n",
                "[display]\nwidth = \"wide\"\nheight = 1080\n",
                "[display]\nwidth = 2560\nheight = 1440\nscale = 50\n",
                "[display]\nwidth = 2560\nheight = 1440\nscale = -100\n",
                "[display]\nscale = \"big\"\n"
            }) {
                Config cfg = Config.Parse(bad);
                Assert(cfg.Display.Width == 1920 && cfg.Display.Height == 1080 && cfg.Display.Scale == 0,
                    "invalid display did not fall back: " + bad);
            }
        });

        check("ConfigStore surgical updates preserve comments, inline comments, and sibling sections", delegate {
            string root = TempDir("cfg-comments");
            try {
                string path = ConfigStore.FilePath(root);
                string initial =
                    "# Keep this header\r\n" +
                    "[display]\r\n" +
                    "width = 1920 # keep width note\r\n" +
                    "height = 1080\r\n" +
                    "scale = 0\r\n" +
                    "presets = [\r\n" +
                    "  # My monitor\r\n" +
                    "  \"1920x1200\" # no trailing comma\r\n" +
                    "]\r\n" +
                    "\r\n" +
                    "[apps]\r\n" +
                    "# My games\r\n" +
                    "registered = []\r\n";
                File.WriteAllText(path, initial, new UTF8Encoding(false));

                ConfigStore.SetDisplay(root, DisplaySettings.Parse("2560x1600x125"));
                Assert(ConfigStore.AddPreset(root, 3440, 1440, "UW"), "AddPreset should add new preset");
                Assert(!ConfigStore.AddPreset(root, 3440, 1440, "Other"), "AddPreset added duplicate");
                string[] apps = ConfigStore.RegisterApp(root, @"C:\Games\Celeste.exe");
                apps = ConfigStore.RegisterApp(root, @"C:\Users\O'Brien\Tool.exe");
                Assert(apps.Length == 2, "expected 2 registered apps");

                string text = File.ReadAllText(path, Encoding.UTF8);
                Assert(text.Contains("# Keep this header"), "header comment lost");
                Assert(text.Contains("width = 2560 # keep width note"), "inline width comment lost:\n" + text);
                Assert(text.Contains("# My monitor"), "array comment lost");
                Assert(text.Contains("# no trailing comma"), "inline array comment lost");
                Assert(text.Contains("# My games"), "apps comment lost");
                Assert(text.Contains("'C:\\Games\\Celeste.exe'"), "Windows path not emitted as clean literal string:\n" + text);

                Config reloaded = ConfigStore.Load(root);
                Assert(reloaded.Display.Width == 2560 && reloaded.Display.Height == 1600 && reloaded.Display.Scale == 125, "display reload mismatch");
                Assert(reloaded.Presets.Length == 2 && reloaded.Presets[1].Width == 3440 && reloaded.Presets[1].DisplayTag == "UW", "preset reload mismatch");
                Assert(reloaded.RegisteredApps.Length == 2
                    && reloaded.RegisteredApps[0] == @"C:\Games\Celeste.exe"
                    && reloaded.RegisteredApps[1] == @"C:\Users\O'Brien\Tool.exe", "apps reload mismatch");
            } finally {
                Directory.Delete(root, true);
            }
        });

        check("ConfigStore enforces the 16 registered apps cap with annex.toml guidance", delegate {
            string root = TempDir("cfg-cap");
            try {
                for (int i = 0; i < 16; i++)
                    ConfigStore.RegisterApp(root, @"C:\Apps\app" + i + ".exe");
                // Re-registering an existing path is idempotent even at 16.
                Assert(ConfigStore.RegisterApp(root, @"C:\Apps\APP0.EXE").Length == 16, "existing app failed at cap");
                bool rejected = false;
                try { ConfigStore.RegisterApp(root, @"C:\Apps\app16.exe"); }
                catch (IOException ex) { rejected = ex.Message.Contains("annex.toml"); }
                Assert(rejected, "17th app was accepted or missing annex.toml guidance");
            } finally {
                Directory.Delete(root, true);
            }
        });

        check("ConfigStore migrates legacy display.cfg, resolutions.cfg, and child-apps.txt into annex.toml", delegate {
            string root = TempDir("cfg-migrate");
            try {
                File.WriteAllText(Path.Combine(root, "display.cfg"), "2560x1440x150", new UTF8Encoding(false));
                File.WriteAllText(Path.Combine(root, "resolutions.cfg"), "# old\r\n2560x1440 QHD\r\n3840x2160 4K\r\n", new UTF8Encoding(false));
                string appPath = @"C:\Games\Legacy\game.exe";
                File.WriteAllLines(Path.Combine(root, "child-apps.txt"),
                    new[] { Convert.ToBase64String(Encoding.UTF8.GetBytes(appPath)) }, new UTF8Encoding(false));

                Config cfg = ConfigStore.Load(root);
                Assert(cfg.Display.Width == 2560 && cfg.Display.Height == 1440 && cfg.Display.Scale == 150, "display.cfg not migrated");
                Assert(cfg.Presets.Length == 2 && cfg.Presets[0].DisplayTag == "QHD" && cfg.Presets[1].Width == 3840, "resolutions.cfg not migrated");
                Assert(cfg.RegisteredApps.Length == 1 && cfg.RegisteredApps[0] == appPath, "child-apps.txt not migrated");
                Assert(File.Exists(ConfigStore.FilePath(root)), "annex.toml not created");
                Assert(!File.Exists(Path.Combine(root, "display.cfg"))
                    && !File.Exists(Path.Combine(root, "resolutions.cfg"))
                    && !File.Exists(Path.Combine(root, "child-apps.txt")), "legacy config files not cleaned up");
            } finally {
                Directory.Delete(root, true);
            }
        });

        check("StateCodec round-trips all fields, skips unknown tags, and rejects corrupt payloads", delegate {
            string hostId = MakeHostId(@"C:\Program Files\Sunshine\sunshine.exe");
            string identityA = new string('a', 64);
            string identityB = new string('b', 64);
            var original = new StateData {
                Credential = new byte[] { 1, 2, 3, 4, 5 },
                Backdrop = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A },
                HostSelection = hostId,
            };
            original.LaunchReceipts["0123456789abcdef"] = new HostLaunchReceipt(42, 987654321L, identityA);
            original.LaunchReceipts["fedcba9876543210"] = new HostLaunchReceipt(99, 123456789L, identityB);

            byte[] encoded = StateCodec.Encode(original);
            StateData decoded = StateCodec.Decode(encoded);
            Assert(decoded.Credential != null && decoded.Credential.SequenceEqual(original.Credential), "credential mismatch");
            Assert(decoded.Backdrop != null && decoded.Backdrop.SequenceEqual(original.Backdrop), "backdrop mismatch");
            Assert(decoded.HostSelection == hostId, "host selection mismatch");
            Assert(decoded.LaunchReceipts.Count == 2
                && decoded.GetReceipt("0123456789abcdef").ProcessId == 42
                && decoded.GetReceipt("fedcba9876543210").ProfileIdentity == identityB, "receipts mismatch");

            // Forward compatibility: append an unknown tag (tag = 99) before a known trailing record.
            byte[] withUnknown;
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true)) {
                w.Write(encoded);
                w.Write((byte)99);
                w.Write(4);
                w.Write(new byte[] { 0xDE, 0xAD, 0xBE, 0xEF });
                w.Flush();
                withUnknown = ms.ToArray();
            }
            StateData fwd = StateCodec.Decode(withUnknown);
            Assert(fwd.HostSelection == hostId && fwd.Credential.Length == 5, "unknown tag broke decoding");

            // Corrupt / truncated / wrong magic / wrong version decode safely to empty state.
            byte[] badMagic = (byte[])encoded.Clone(); badMagic[0] = (byte)'X';
            byte[] badVer = (byte[])encoded.Clone(); badVer[4] = 99;
            byte[] truncated = encoded.Take(encoded.Length - 3).ToArray();
            foreach (byte[] bad in new[] { Array.Empty<byte>(), new byte[] { 1, 2, 3 }, badMagic, badVer, truncated }) {
                StateData empty = StateCodec.Decode(bad);
                Assert(empty.Credential == null && empty.Backdrop == null && empty.HostSelection == null && empty.LaunchReceipts.Count == 0,
                    "corrupt binary state was accepted");
            }
        });

        check("StateStore ClearCredential preserves other fields and fails loudly when annex.state is read-only", delegate {
            string root = TempDir("state-cred");
            try {
                string hostId = MakeHostId(Path.Combine(root, "sunshine.exe"));
                StateStore.SetCredential(root, new byte[] { 10, 20, 30 });
                StateStore.SetBackdrop(root, new byte[] { 0x89, 0x50, 0x4E, 0x47 });
                StateStore.SetHostSelection(root, hostId);

                string path = StateStore.FilePath(root);
                File.SetAttributes(path, FileAttributes.ReadOnly);
                bool denied = false;
                try { StateStore.ClearCredential(root); }
                catch (UnauthorizedAccessException) { denied = true; }
                Assert(denied && StateStore.HasCredential(root), "read-only annex.state silently claimed credential cleared");

                File.SetAttributes(path, FileAttributes.Normal);
                StateStore.ClearCredential(root);
                StateData after = StateStore.Load(root);
                Assert(after.Credential == null, "credential not cleared");
                Assert(after.Backdrop != null && after.Backdrop.Length == 4, "ClearCredential erased backdrop");
                Assert(after.HostSelection == hostId, "ClearCredential erased host selection");
            } finally {
                string p = StateStore.FilePath(root);
                if (File.Exists(p)) File.SetAttributes(p, FileAttributes.Normal);
                Directory.Delete(root, true);
            }
        });

        check("StateStore migrates legacy cred.bin, stage-backdrop.png, host-selection.txt, and launch receipt", delegate {
            string root = TempDir("state-migrate");
            string legacyReceipts = Path.Combine(root, "legacy-receipts");
            Directory.CreateDirectory(legacyReceipts);
            string prevLegacyRoot = StateStore.LegacyReceiptRoot;
            StateStore.LegacyReceiptRoot = legacyReceipts;
            try {
                byte[] credBytes = { 9, 8, 7, 6 };
                byte[] pngBytes = { 0x89, 0x50, 0x4E, 0x47, 1, 2 };
                string hostId = MakeHostId(Path.Combine(root, "sunshine.exe"));
                string receiptKey = "a1b2c3d4e5f60708";
                string receiptIdentity = new string('c', 64);

                File.WriteAllBytes(Path.Combine(root, "cred.bin"), credBytes);
                File.WriteAllBytes(Path.Combine(root, "stage-backdrop.png"), pngBytes);
                File.WriteAllText(Path.Combine(root, "host-selection.txt"), hostId, new UTF8Encoding(false));
                string legacyReceiptFile = Path.Combine(legacyReceipts, "launch-" + receiptKey + ".txt");
                File.WriteAllText(legacyReceiptFile, "512|777777|" + receiptIdentity, new UTF8Encoding(false));

                StateData loaded = StateStore.Load(root);
                Assert(loaded.Credential != null && loaded.Credential.SequenceEqual(credBytes), "cred.bin not migrated");
                Assert(loaded.Backdrop != null && loaded.Backdrop.SequenceEqual(pngBytes), "stage-backdrop.png not migrated");
                Assert(loaded.HostSelection == hostId, "host-selection.txt not migrated");
                Assert(File.Exists(StateStore.FilePath(root)), "annex.state not created");
                Assert(!File.Exists(Path.Combine(root, "cred.bin"))
                    && !File.Exists(Path.Combine(root, "stage-backdrop.png"))
                    && !File.Exists(Path.Combine(root, "host-selection.txt")), "legacy state files not cleaned up");

                HostLaunchReceipt receipt = StateStore.GetLaunchReceipt(root, receiptKey);
                Assert(receipt != null && receipt.ProcessId == 512 && receipt.StartTimeUtcTicks == 777777
                    && receipt.ProfileIdentity == receiptIdentity, "legacy launch receipt not migrated");
                Assert(!File.Exists(legacyReceiptFile), "legacy launch receipt file not cleaned up");
                Assert(StateStore.Load(root).GetReceipt(receiptKey) != null, "migrated receipt not stored in annex.state");
            } finally {
                StateStore.LegacyReceiptRoot = prevLegacyRoot;
                Directory.Delete(root, true);
            }
        });

        check("Concurrent updates to StateStore and ConfigStore preserve all fields without lost writes", delegate {
            string root = TempDir("store-concurrent");
            try {
                string hostId = MakeHostId(Path.Combine(root, "sunshine.exe"));
                string idHex = new string('d', 64);

                Task[] stateTasks = {
                    Task.Run(() => { for (int i = 0; i < 12; i++) StateStore.SetCredential(root, new byte[] { 1, (byte)(i + 1) }); }),
                    Task.Run(() => { for (int i = 0; i < 12; i++) StateStore.SetBackdrop(root, new byte[] { 2, (byte)(i + 1) }); }),
                    Task.Run(() => { for (int i = 0; i < 12; i++) StateStore.SetHostSelection(root, i % 2 == 0 ? HostSelection.NoneId : hostId); }),
                    Task.Run(() => { for (int i = 0; i < 12; i++) StateStore.SetLaunchReceipt(root, "key" + (i % 4), new HostLaunchReceipt(100 + i, 5000 + i, idHex)); }),
                };
                Task.WaitAll(stateTasks);
                StateData s = StateStore.Load(root);
                Assert(s.Credential != null && s.Credential.Length == 2 && s.Credential[1] == 12, "lost credential write");
                Assert(s.Backdrop != null && s.Backdrop.Length == 2 && s.Backdrop[1] == 12, "lost backdrop write");
                Assert(s.HostSelection == hostId, "lost host selection write");
                Assert(s.LaunchReceipts.Count == 4, "lost receipt writes: " + s.LaunchReceipts.Count);

                Task[] cfgTasks = {
                    Task.Run(() => { for (int i = 0; i < 8; i++) ConfigStore.SetDisplay(root, DisplaySettings.Parse((1600 + i * 16) + "x900")); }),
                    Task.Run(() => { for (int i = 0; i < 6; i++) ConfigStore.AddPreset(root, 1200 + i * 100, 800); }),
                    Task.Run(() => { for (int i = 0; i < 6; i++) ConfigStore.RegisterApp(root, @"C:\Games\App" + i + ".exe"); }),
                };
                Task.WaitAll(cfgTasks);
                Config c = ConfigStore.Load(root);
                Assert(c.Display.Width == 1600 + 7 * 16 && c.Display.Height == 900, "lost display write: " + c.Display.Format());
                Assert(c.Presets.Length == 3 + 6, "lost preset writes: " + c.Presets.Length);
                Assert(c.RegisteredApps.Length == 6, "lost app writes: " + c.RegisteredApps.Length);
            } finally {
                Directory.Delete(root, true);
            }
        });
    }
}
