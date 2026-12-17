using System;
using System.Collections.Generic;
using System.IO;
using Annex.Platform;
using Annex.Core;
using Annex.App;

// Compiled against Annex.csproj via InternalsVisibleTo; no real logoff or machine changes.
static class RegressionTests
{
    static int failures, checks;

    static void Check(string name, Action test)
    {
        checks++;
        try { test(); Console.WriteLine("PASS " + name); }
        catch (Exception ex) { failures++; Console.WriteLine("FAIL " + name + ": " + ex.GetBaseException().Message); }
    }

    static void Settings(string text, int width, int height, int scale)
    {
        DisplaySettings value = DisplaySettings.Parse(text);
        Test.Assert(value.Width == width && value.Height == height && value.Scale == scale, "wrong display settings: " + value.Format());
    }

    static void EndSession(uint child, uint current, uint console, bool shouldLogoff)
    {
        uint? target = null;
        var controller = new ChildSessionController(() => child, id => target = id);
        bool refused = Test.Refused<InvalidOperationException>(() => controller.EndSession(current, console));
        Test.Assert(shouldLogoff ? target == child && !refused : target == null && refused, "unsafe or incorrect logoff target");
    }

    [STAThread]
    public static int Main()
    {
        HostController.WebReady = _ => true; // fixtures have no real listener
        Check("display settings parse valid forms and fall back atomically on invalid input", delegate {
            Settings(null, 1920, 1080, 0);
            Settings("2800x1272xAuto", 2800, 1272, DisplaySettings.AutoScale);
            Settings("2800x1272x225", 2800, 1272, 225);
            Settings(" 2560 X 1440 x 150\r\n", 2560, 1440, 150);
            Settings("200x200x100", 200, 200, 100);
            Settings("8192x8192x500", 8192, 8192, 500);
            foreach (string input in new[] { "2800x1272", "2800x1272x0", "", "2800", "2800xinvalid", "2800x1272xinvalid", "0x1080", "-1x1080", "8193x1080", "1920x199", "1920x1080x99", "1920x1080x501", "1920x1080x150x200", "999999999999x1080" })
                Settings(input, 1920, 1080, 0);
        });
        Check("child session logoff guard permits only real child sessions", delegate {
            EndSession(7, 1, 1, true);
            EndSession(uint.MaxValue, 1, 1, false);
            EndSession(0, 1, 1, false);
            EndSession(3, 3, 1, false);
            EndSession(1, 3, 1, false);
            EndSession(7, 1, uint.MaxValue, true);
            bool called = false;
            var controller = new ChildSessionController(() => throw new IOException("lookup failed"), _ => called = true);
            Test.Assert(Test.Refused<IOException>(() => controller.EndSession(1, 1)) && !called, "logoff called or error lost after failed lookup");
        });
        Check("password reset reports failure when state file cannot be updated", delegate {
            using (var dir = Test.Temp("credential")) {
                string path = StateStore.FilePath(dir);
                string prevBase = Program.baseDir, prevLog = AppLog.LogPath;
                try {
                    Program.baseDir = dir; AppLog.LogPath = Path.Combine(dir, "launcher.log");
                    StateStore.SetCredential(dir, new byte[] { 1, 2, 3, 4 });
                    File.SetAttributes(path, FileAttributes.ReadOnly);
                    Test.Assert(Program.Main(new[] { "-resetpass" }) != 0 && StateStore.HasCredential(dir), "reset reported success but retained the password");
                    File.SetAttributes(path, FileAttributes.Normal);
                    Test.Assert(Program.Main(new[] { "-resetpass" }) == 0 && !StateStore.HasCredential(dir), "reset did not clear the password");
                } finally { Program.baseDir = prevBase; AppLog.LogPath = prevLog; }
            }
        });
        Check("detach command signals only the matching install root", delegate {
            using (var dirA = Test.Temp("detach-a"))
            using (var dirB = Test.Temp("detach-b")) {
                string prevBase = Program.baseDir, prevLog = AppLog.LogPath;
                try {
                    Program.baseDir = dirA; AppLog.LogPath = Path.Combine(dirA, "launcher.log");
                    Test.Assert(Program.Main(new[] { "-detach" }) != 0, "detach succeeded without an active listener");
                    using (var evA = new System.Threading.EventWaitHandle(false, System.Threading.EventResetMode.AutoReset, Program.DetachEventName(dirA)))
                    using (var evB = new System.Threading.EventWaitHandle(false, System.Threading.EventResetMode.AutoReset, Program.DetachEventName(dirB))) {
                        Test.Assert(Program.Main(new[] { "-detach" }) == 0, "detach failed to signal matching listener");
                        Test.Assert(evA.WaitOne(0), "matching detach event was not set");
                        Test.Assert(!evB.WaitOne(0), "unrelated install detach event was set");
                    }
                } finally { Program.baseDir = prevBase; AppLog.LogPath = prevLog; }
            }
        });
        Check("custom RDP scale restores originals on clear and after partial failure", delegate {
            var props = new Dictionary<string, object>(StringComparer.Ordinal) { { "DesktopScaleFactor", 150u }, { "DeviceScaleFactor", 140u } };
            var settings = new RdpScaleSettings(n => props[n], (n, v) => props[n] = v);
            settings.Apply(225); Test.Assert((uint)props["DesktopScaleFactor"] == 225, "custom scale not applied");
            settings.Apply(250); settings.Apply(DisplaySettings.AutoScale);
            Test.Assert((uint)props["DesktopScaleFactor"] == 150 && (uint)props["DeviceScaleFactor"] == 140, "previous scale override leaked");

            props["DesktopScaleFactor"] = 100u; props["DeviceScaleFactor"] = 100u;
            bool failOnce = true;
            var partial = new RdpScaleSettings(n => props[n], (n, v) => {
                if (n == "DeviceScaleFactor" && failOnce) { failOnce = false; throw new InvalidOperationException("COM failure"); }
                props[n] = v;
            });
            Test.Assert(Test.Refused<InvalidOperationException>(() => partial.Apply(225)), "expected failure");
            partial.Apply(DisplaySettings.AutoScale);
            Test.Assert((uint)props["DesktopScaleFactor"] == 100 && (uint)props["DeviceScaleFactor"] == 100, "partly applied override was not restored");
        });

        DesktopSetupTests.Run(Check);
        HostDiscoveryTests.Run(Check);
        HostProfileTests.Run(Check);
        AgentMessageTests.Run(Check);
        ChildAppTests.Run(Check);
        SessionAgentTests.Run(Check);
        SessionExecTests.Run(Check);
        LauncherTests.Run(Check);
        StorageTests.Run(Check);
        Console.WriteLine("C#: " + (checks - failures) + "/" + checks + " passed");
        return failures == 0 ? 0 : 1;
    }
}
