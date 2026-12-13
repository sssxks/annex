using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using Annex.Core;

static class SessionExecTests
{
    public static void Run(Action<string, Action> check)
    {
        check("exec arg parser stops at command token, preserves flags, handles --/help, and rejects invalid combos", delegate {
            var fakeEnv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { { "INHERITED_KEY", "from-caller" } };
            ExecParseResult parsed = ExecArgs.Parse(
                new[] { "--cwd", @"C:\work", "-e", "FOO=bar=baz", "-e", "INHERITED_KEY", "--timeout", "5000", "uv", "run", "--with", "pywinauto", "python", "-X", "utf8", "-c", "print(1)" },
                @"C:\default", k => fakeEnv.TryGetValue(k, out string val) ? val : null, stdinRedirected: true);
            Test.Assert(parsed.Error == null && !parsed.ShowHelp && parsed.Request != null && parsed.Request.Executable == "uv", "valid exec command rejected: " + parsed.Error);
            Test.Assert(parsed.Request.Arguments.Length == 8 && parsed.Request.Arguments[4] == "-X" && parsed.Request.Arguments[7] == "print(1)", "child flags altered");
            Test.Assert(parsed.Request.WorkingDirectory == @"C:\work" && parsed.Request.Environment["FOO"] == "bar=baz" && parsed.Request.Environment["INHERITED_KEY"] == "from-caller", "cwd/env wrong");
            Test.Assert(parsed.Request.TimeoutMs == 5000 && parsed.Request.ForwardStdin && !parsed.Request.Detach, "wrong exec flags");

            ExecParseResult dashCmd = ExecArgs.Parse(new[] { "--no-stdin", "--", "-tool", "--help" }, @"C:\a", _ => null, stdinRedirected: true);
            Test.Assert(dashCmd.Request != null && dashCmd.Request.Executable == "-tool" && dashCmd.Request.Arguments[0] == "--help" && !dashCmd.Request.ForwardStdin, "-- separator failed");
            Test.Assert(ExecArgs.Parse(new[] { "--help" }, @"C:\a", _ => null, false).ShowHelp, "--help not recognized");
            foreach (string[] bad in new[] { Array.Empty<string>(), new[] { "--unknown", "cmd" }, new[] { "--stdin", "--no-stdin", "cmd" }, new[] { "--detach", "--timeout", "100", "cmd" }, new[] { "--timeout", "0", "cmd" } })
                Test.Assert(ExecArgs.Parse(bad, @"C:\a", _ => null, false).Error != null, "invalid args accepted");
        });
        check("exec wire framing round trips requests/binary frames and rejects malformed frames", delegate {
            var req = new ExecRequest("python.exe", new[] { "-c", "print('日本語')" }, @"C:\dir", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { { "LANG", "日本語" } }, false, true, true, 2500);
            ExecRequest decoded = ExecWire.DecodeRequest(ExecWire.EncodeRequest(req));
            Test.Assert(decoded.Executable == req.Executable && decoded.Arguments.Length == 2 && decoded.Arguments[1] == "print('日本語')" && decoded.Environment["LANG"] == "日本語" && decoded.ShowWindow && decoded.ForwardStdin && decoded.TimeoutMs == 2500 && !decoded.Detach, "request round-trip corrupted");

            using (var ms = new MemoryStream()) using (var gate = new SemaphoreSlim(1, 1)) {
                byte[] binary = { 0, 1, 2, 255, 13, 10, 0, 42 };
                ExecWire.WriteFrameAsync(ms, gate, ExecFrameKind.Stdout, binary, CancellationToken.None).GetAwaiter().GetResult();
                ms.Position = 0;
                ExecFrame frame = ExecWire.ReadFrameAsync(ms, CancellationToken.None).GetAwaiter().GetResult();
                Test.Assert(frame != null && frame.Kind == ExecFrameKind.Stdout && frame.Payload.Length == binary.Length && frame.Payload[3] == 255, "binary frame corrupted");
            }
            foreach (byte[] bad in new[] { new byte[] { 99, 0, 0, 0, 0 }, new byte[] { (byte)ExecFrameKind.Stdout, 0xFF, 0xFF, 0xFF, 0x7F }, new byte[] { (byte)ExecFrameKind.Stdout, 4, 0, 0, 0, 1, 2 } })
                using (var ms = new MemoryStream(bad))
                    Test.Assert(Test.Refused<InvalidDataException, EndOfStreamException>(() => ExecWire.ReadFrameAsync(ms, CancellationToken.None).GetAwaiter().GetResult()), "malformed frame accepted");
        });
        check("exec preserves cmd switches, shell expressions and exit codes", delegate {
            foreach (var args in new[] {
                new[] { "/d", "/c", "exit /b 37" },
                new[] { "/D", "/S", "/C", "echo guest-ok & exit /b 37" },
                new[] { "/c", "exit", "/b", "37" }
            }) {
                var request = new ExecRequest("cmd.exe", args, Environment.SystemDirectory, null, false, false, false, 0);
                using (var child = Process.Start(ExecProcess.BuildStartInfo(request, Environment.GetEnvironmentVariable))) {
                    child.StandardInput.Close();
                    Test.Assert(child.WaitForExit(5000) && child.ExitCode == 37, "cmd failed: " + string.Join(" ", args));
                    if (args.Length == 4 && args[1] == "/S")
                        Test.Assert(child.StandardOutput.ReadToEnd().Trim() == "guest-ok", "shell expression lost");
                }
            }
        });
        check("exec resolves relative/PATH .cmd scripts and streams stdout, stderr, env, cwd, and exit code", delegate {
            using (var dir = Test.Temp("exec dir")) {
                string script = Path.Combine(dir, "emit.cmd");
                File.WriteAllText(script, "@echo off\r\necho OUT:%ANNEX_TEST_VAL%:%~1\r\necho ERR:%CD% 1>&2\r\nexit /b 17\r\n");
                var pathEnv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { { "PATH", dir } };
                Test.Assert(string.Equals(ExecProcess.ResolveExecutable("emit", null, pathEnv, _ => null), script, StringComparison.OrdinalIgnoreCase), "PATH .cmd not resolved");
                Test.Assert(string.Equals(ExecProcess.ResolveExecutable(@".\emit", dir, null, _ => null), script, StringComparison.OrdinalIgnoreCase), "relative .cmd not resolved");
                ProcessStartInfo psi = ExecProcess.BuildStartInfo(new ExecRequest("emit", new[] { "hello world" }, dir, pathEnv, false, false, false, 0), _ => null);
                Test.Assert(psi.FileName.EndsWith("cmd.exe", StringComparison.OrdinalIgnoreCase) && psi.Arguments.StartsWith("/d /s /c ", StringComparison.Ordinal), "batch script not wrapped with cmd.exe");

                string pipeName = "Annex.ExecTest." + Guid.NewGuid().ToString("N");
                using (ExecServer.StartForTesting(pipeName, _ => true, () => true, null))
                using (var stdout = new MemoryStream()) using (var stderr = new MemoryStream()) {
                    var req = new ExecRequest(@".\emit.cmd", new[] { "hello spaced" }, dir, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { { "ANNEX_TEST_VAL", "ok-42" } }, false, false, false, 0);
                    int code = ExecClient.RunOverPipe(pipeName, req, null, null, stdout, stderr, registerCancelKey: false);
                    string outText = Encoding.UTF8.GetString(stdout.ToArray()), errText = Encoding.UTF8.GetString(stderr.ToArray());
                    Test.Assert(code == 17 && outText.IndexOf("OUT:ok-42:hello spaced", StringComparison.Ordinal) >= 0 && errText.IndexOf(dir, StringComparison.OrdinalIgnoreCase) >= 0, "exec stream mismatch: code=" + code + " out=" + outText + " err=" + errText);
                }
            }
        });
        check("exec server forwards stdin, enforces timeout, kills job on disconnect, and checks guards/detach", delegate {
            string pipe = "Annex.ExecFull." + Guid.NewGuid().ToString("N");
            using (ExecServer.StartForTesting(pipe, _ => true, () => true, null)) {
                using (var stdin = new MemoryStream(Encoding.UTF8.GetBytes("alpha\r\nbeta\r\n")))
                using (var stdout = new MemoryStream()) using (var stderr = new MemoryStream()) {
                    int code = ExecClient.RunOverPipe(pipe, new ExecRequest("findstr.exe", new[] { "^" }, Environment.SystemDirectory, null, false, false, true, 0), null, stdin, stdout, stderr, false);
                    string outText = Encoding.UTF8.GetString(stdout.ToArray());
                    Test.Assert(code == 0 && outText.Contains("alpha") && outText.Contains("beta"), "stdin not echoed: " + code);
                }
                using (var stdout = new MemoryStream()) using (var stderr = new MemoryStream()) {
                    var clock = Stopwatch.StartNew();
                    int code = ExecClient.RunOverPipe(pipe, new ExecRequest("ping.exe", new[] { "-n", "30", "127.0.0.1" }, Environment.SystemDirectory, null, false, false, false, 300), null, null, stdout, stderr, false);
                    Test.Assert(code == 124 && clock.ElapsedMilliseconds < 5000, "timeout failed: " + code);
                }
                int childPid;
                using (var client = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous))
                using (var gate = new SemaphoreSlim(1, 1)) {
                    client.Connect(2000);
                    ExecWire.WriteFrameAsync(client, gate, ExecFrameKind.Request, ExecWire.EncodeRequest(new ExecRequest("ping.exe", new[] { "-n", "30", "127.0.0.1" }, Environment.SystemDirectory, null, false, false, false, 0)), CancellationToken.None).GetAwaiter().GetResult();
                    ExecFrame started = ExecWire.ReadFrameAsync(client, CancellationToken.None).GetAwaiter().GetResult();
                    Test.Assert(started != null && started.Kind == ExecFrameKind.Started, "missing Started frame");
                    childPid = ExecWire.DecodeInt32(started.Payload);
                }
                Test.Assert(SpinWait.SpinUntil(() => { try { using (Process p = Process.GetProcessById(childPid)) return p.HasExited; } catch (ArgumentException) { return true; } }, 5000), "child " + childPid.ToString(CultureInfo.InvariantCulture) + " survived disconnect");

                using (var stdout = new MemoryStream()) using (var stderr = new MemoryStream())
                    Test.Assert(ExecClient.RunOverPipe(pipe, new ExecRequest("cmd.exe", new[] { "/c", "exit", "0" }, Environment.SystemDirectory, null, true, false, false, 0), null, null, stdout, stderr, false) == 0, "detached launch failed");
            }
            string inactivePipe = "Annex.ExecInactive." + Guid.NewGuid().ToString("N");
            using (ExecServer.StartForTesting(inactivePipe, _ => true, () => false, null))
            using (var stdout = new MemoryStream()) using (var stderr = new MemoryStream()) {
                int code = ExecClient.RunOverPipe(inactivePipe, new ExecRequest("cmd.exe", new[] { "/c", "exit", "0" }, Environment.SystemDirectory, null, false, false, false, 0), null, null, stdout, stderr, false);
                Test.Assert(code == 1 && Encoding.UTF8.GetString(stderr.ToArray()).IndexOf("child desktop", StringComparison.OrdinalIgnoreCase) >= 0, "inactive session not refused");
            }
            string authPipe = "Annex.ExecAuth." + Guid.NewGuid().ToString("N");
            using (ExecServer.StartForTesting(authPipe, _ => false, () => true, null))
            using (var stdout = new MemoryStream()) using (var stderr = new MemoryStream())
                Test.Assert(ExecClient.RunOverPipe(authPipe, new ExecRequest("cmd.exe", new[] { "/c", "exit", "0" }, Environment.SystemDirectory, null, false, false, false, 0), null, null, stdout, stderr, false) == 1, "unauthorized caller accepted");
        });
    }
}
