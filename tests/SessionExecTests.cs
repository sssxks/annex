using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using Annex.Core;
using Annex.Platform;

static class SessionExecTests
{
    static void Assert(bool value, string message) { if (!value) throw new Exception(message); }

    static bool Refused(Action action)
    {
        try { action(); return false; }
        catch (InvalidDataException) { return true; }
        catch (EndOfStreamException) { return true; }
    }

    public static void Run(Action<string, Action> check)
    {
        check("exec arg parser stops at first command token and preserves child flags verbatim", delegate {
            var fakeEnv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) {
                { "INHERITED_KEY", "from-caller" }
            };
            ExecParseResult parsed = ExecArgs.Parse(
                new[] { "--cwd", @"C:\work", "-e", "FOO=bar=baz", "-e", "INHERITED_KEY", "--timeout", "5000", "uv", "run", "--with", "pywinauto", "python", "-X", "utf8", "-c", "print(1)" },
                @"C:\default",
                k => fakeEnv.TryGetValue(k, out string val) ? val : null,
                stdinRedirected: true);
            Assert(parsed.Error == null && !parsed.ShowHelp && parsed.Request != null, "valid exec command rejected: " + parsed.Error);
            Assert(parsed.Request.Executable == "uv", "wrong executable");
            Assert(parsed.Request.Arguments.Length == 8 && parsed.Request.Arguments[4] == "-X" && parsed.Request.Arguments[7] == "print(1)", "child flags were altered");
            Assert(parsed.Request.WorkingDirectory == @"C:\work", "wrong cwd");
            Assert(parsed.Request.Environment["FOO"] == "bar=baz", "env value with '=' truncated");
            Assert(parsed.Request.Environment["INHERITED_KEY"] == "from-caller", "inherited env missing");
            Assert(parsed.Request.TimeoutMs == 5000 && parsed.Request.ForwardStdin && !parsed.Request.Detach, "wrong exec flags");
        });

        check("exec arg parser handles -- separator, help, and rejects invalid combinations", delegate {
            ExecParseResult dashCmd = ExecArgs.Parse(new[] { "--no-stdin", "--", "-tool", "--help" }, @"C:\a", _ => null, stdinRedirected: true);
            Assert(dashCmd.Request != null && dashCmd.Request.Executable == "-tool" && dashCmd.Request.Arguments[0] == "--help" && !dashCmd.Request.ForwardStdin, "-- separator failed");

            ExecParseResult help = ExecArgs.Parse(new[] { "--help" }, @"C:\a", _ => null, stdinRedirected: false);
            Assert(help.ShowHelp && help.Request == null && help.Error == null, "--help not recognized");

            Assert(ExecArgs.Parse(Array.Empty<string>(), @"C:\a", _ => null, false).Error != null, "empty args accepted");
            Assert(ExecArgs.Parse(new[] { "--unknown", "cmd" }, @"C:\a", _ => null, false).Error != null, "unknown flag accepted");
            Assert(ExecArgs.Parse(new[] { "--stdin", "--no-stdin", "cmd" }, @"C:\a", _ => null, false).Error != null, "contradictory stdin flags accepted");
            Assert(ExecArgs.Parse(new[] { "--detach", "--timeout", "100", "cmd" }, @"C:\a", _ => null, false).Error != null, "detach with timeout accepted");
            Assert(ExecArgs.Parse(new[] { "--timeout", "0", "cmd" }, @"C:\a", _ => null, false).Error != null, "zero timeout accepted");
        });

        check("exec wire framing round trips requests and rejects malformed frames", delegate {
            var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { { "LANG", "日本語" } };
            var req = new ExecRequest("python.exe", new[] { "-c", "print('日本語')" }, @"C:\dir", env, false, true, true, 2500);
            ExecRequest decoded = ExecWire.DecodeRequest(ExecWire.EncodeRequest(req));
            Assert(decoded.Executable == req.Executable && decoded.Arguments.Length == 2 && decoded.Arguments[1] == "print('日本語')", "request args corrupted");
            Assert(decoded.WorkingDirectory == req.WorkingDirectory && decoded.Environment["LANG"] == "日本語", "request env corrupted");
            Assert(decoded.ShowWindow && decoded.ForwardStdin && decoded.TimeoutMs == 2500 && !decoded.Detach, "request flags corrupted");

            using (var ms = new MemoryStream())
            using (var gate = new SemaphoreSlim(1, 1)) {
                byte[] binary = { 0, 1, 2, 255, 13, 10, 0, 42 };
                ExecWire.WriteFrameAsync(ms, gate, ExecFrameKind.Stdout, binary, CancellationToken.None).GetAwaiter().GetResult();
                ms.Position = 0;
                ExecFrame frame = ExecWire.ReadFrameAsync(ms, CancellationToken.None).GetAwaiter().GetResult();
                Assert(frame != null && frame.Kind == ExecFrameKind.Stdout && frame.Payload.Length == binary.Length && frame.Payload[3] == 255, "binary frame corrupted");
            }

            using (var badKind = new MemoryStream(new byte[] { 99, 0, 0, 0, 0 }))
                Assert(Refused(() => ExecWire.ReadFrameAsync(badKind, CancellationToken.None).GetAwaiter().GetResult()), "unknown frame kind accepted");
            using (var badLen = new MemoryStream(new byte[] { (byte)ExecFrameKind.Stdout, 0xFF, 0xFF, 0xFF, 0x7F }))
                Assert(Refused(() => ExecWire.ReadFrameAsync(badLen, CancellationToken.None).GetAwaiter().GetResult()), "oversized frame length accepted");
            using (var truncated = new MemoryStream(new byte[] { (byte)ExecFrameKind.Stdout, 4, 0, 0, 0, 1, 2 }))
                Assert(Refused(() => ExecWire.ReadFrameAsync(truncated, CancellationToken.None).GetAwaiter().GetResult()), "truncated frame accepted");
        });

        check("exec resolves relative and PATH .cmd executables safely", delegate {
            string dir = Path.Combine(Path.GetTempPath(), "annex-exec-resolve-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try {
                string script = Path.Combine(dir, "greet.cmd");
                File.WriteAllText(script, "@echo off\r\necho %~1\r\n");

                string resolvedPath = ExecProcess.ResolveExecutable("greet", null, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { { "PATH", dir } }, _ => null);
                Assert(string.Equals(resolvedPath, script, StringComparison.OrdinalIgnoreCase), "PATH .cmd not resolved: " + resolvedPath);

                string resolvedRel = ExecProcess.ResolveExecutable(@".\greet", dir, null, _ => null);
                Assert(string.Equals(resolvedRel, script, StringComparison.OrdinalIgnoreCase), "relative .cmd not resolved: " + resolvedRel);

                var req = new ExecRequest("greet", new[] { "hello world" }, dir, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { { "PATH", dir } }, false, false, false, 0);
                ProcessStartInfo psi = ExecProcess.BuildStartInfo(req, _ => null);
                Assert(psi.FileName.EndsWith("cmd.exe", StringComparison.OrdinalIgnoreCase) && psi.Arguments.StartsWith("/d /s /c ", StringComparison.Ordinal), "batch script not wrapped with cmd.exe");
            }
            finally {
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
            }
        });

        check("exec server streams stdout, stderr, env, cwd, and non-zero exit code over real pipe", delegate {
            string pipeName = "Annex.ExecTest." + Guid.NewGuid().ToString("N");
            string dir = Path.Combine(Path.GetTempPath(), "annex-exec-dir " + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try {
                string script = Path.Combine(dir, "emit.cmd");
                File.WriteAllText(script, "@echo off\r\necho OUT:%ANNEX_TEST_VAL%:%~1\r\necho ERR:%CD% 1>&2\r\nexit /b 17\r\n");
                using (ExecServer.StartForTesting(pipeName, _ => true, () => true, null)) {
                    var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { { "ANNEX_TEST_VAL", "ok-42" } };
                    var req = new ExecRequest(@".\emit.cmd", new[] { "hello spaced" }, dir, env, false, false, false, 0);
                    using (var stdout = new MemoryStream())
                    using (var stderr = new MemoryStream()) {
                        int code = ExecClient.RunOverPipe(pipeName, req, null, null, stdout, stderr, registerCancelKey: false);
                        string outText = Encoding.UTF8.GetString(stdout.ToArray());
                        string errText = Encoding.UTF8.GetString(stderr.ToArray());
                        Assert(code == 17, "expected exit code 17, got " + code.ToString(CultureInfo.InvariantCulture) + " stderr=" + errText);
                        Assert(outText.IndexOf("OUT:ok-42:hello spaced", StringComparison.Ordinal) >= 0, "unexpected stdout: " + outText);
                        Assert(errText.IndexOf(dir, StringComparison.OrdinalIgnoreCase) >= 0, "unexpected stderr/cwd: " + errText);
                    }
                }
            }
            finally {
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
            }
        });

        check("exec server forwards stdin bytes and closes stdin on EOF", delegate {
            string pipeName = "Annex.ExecStdin." + Guid.NewGuid().ToString("N");
            using (ExecServer.StartForTesting(pipeName, _ => true, () => true, null)) {
                var req = new ExecRequest("findstr.exe", new[] { "^" }, Environment.SystemDirectory, null, false, false, true, 0);
                using (var stdin = new MemoryStream(Encoding.UTF8.GetBytes("alpha\r\nbeta\r\n")))
                using (var stdout = new MemoryStream())
                using (var stderr = new MemoryStream()) {
                    int code = ExecClient.RunOverPipe(pipeName, req, null, stdin, stdout, stderr, registerCancelKey: false);
                    string outText = Encoding.UTF8.GetString(stdout.ToArray());
                    Assert(code == 0, "findstr failed with " + code.ToString(CultureInfo.InvariantCulture));
                    Assert(outText.IndexOf("alpha", StringComparison.Ordinal) >= 0 && outText.IndexOf("beta", StringComparison.Ordinal) >= 0, "stdin not echoed: " + outText);
                }
            }
        });

        check("exec server enforces timeout and kills child process tree", delegate {
            string pipeName = "Annex.ExecTimeout." + Guid.NewGuid().ToString("N");
            using (ExecServer.StartForTesting(pipeName, _ => true, () => true, null)) {
                var req = new ExecRequest("ping.exe", new[] { "-n", "30", "127.0.0.1" }, Environment.SystemDirectory, null, false, false, false, 300);
                using (var stdout = new MemoryStream())
                using (var stderr = new MemoryStream()) {
                    var clock = Stopwatch.StartNew();
                    int code = ExecClient.RunOverPipe(pipeName, req, null, null, stdout, stderr, registerCancelKey: false);
                    Assert(code == 124, "expected timeout exit 124, got " + code.ToString(CultureInfo.InvariantCulture));
                    Assert(clock.ElapsedMilliseconds < 5000, "timeout took too long: " + clock.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture));
                }
            }
        });

        check("exec server kills child process via job object when client disconnects abruptly", delegate {
            string pipeName = "Annex.ExecDisconnect." + Guid.NewGuid().ToString("N");
            using (ExecServer.StartForTesting(pipeName, _ => true, () => true, null)) {
                int childPid = 0;
                using (var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous))
                using (var gate = new SemaphoreSlim(1, 1)) {
                    client.Connect(2000);
                    var req = new ExecRequest("ping.exe", new[] { "-n", "30", "127.0.0.1" }, Environment.SystemDirectory, null, false, false, false, 0);
                    ExecWire.WriteFrameAsync(client, gate, ExecFrameKind.Request, ExecWire.EncodeRequest(req), CancellationToken.None).GetAwaiter().GetResult();
                    ExecFrame started = ExecWire.ReadFrameAsync(client, CancellationToken.None).GetAwaiter().GetResult();
                    Assert(started != null && started.Kind == ExecFrameKind.Started, "missing Started frame");
                    childPid = ExecWire.DecodeInt32(started.Payload);
                }
                var deadline = Stopwatch.StartNew();
                bool exited = false;
                while (deadline.ElapsedMilliseconds < 5000) {
                    try {
                        using (Process p = Process.GetProcessById(childPid)) {
                            if (p.HasExited) { exited = true; break; }
                        }
                    }
                    catch (ArgumentException) { exited = true; break; }
                    Thread.Sleep(50);
                }
                Assert(exited, "child process " + childPid.ToString(CultureInfo.InvariantCulture) + " survived client disconnect");
            }
        });

        check("exec server supports detached launches and rejects unauthorized or inactive sessions", delegate {
            string pipeName = "Annex.ExecGuards." + Guid.NewGuid().ToString("N");
            using (ExecServer.StartForTesting(pipeName, _ => true, () => false, null)) {
                var req = new ExecRequest("cmd.exe", new[] { "/c", "exit", "0" }, Environment.SystemDirectory, null, false, false, false, 0);
                using (var stdout = new MemoryStream())
                using (var stderr = new MemoryStream()) {
                    int code = ExecClient.RunOverPipe(pipeName, req, null, null, stdout, stderr, registerCancelKey: false);
                    Assert(code == 1 && Encoding.UTF8.GetString(stderr.ToArray()).IndexOf("child desktop", StringComparison.OrdinalIgnoreCase) >= 0, "inactive session was not refused");
                }
            }

            string authPipe = "Annex.ExecAuth." + Guid.NewGuid().ToString("N");
            using (ExecServer.StartForTesting(authPipe, _ => false, () => true, null)) {
                var req = new ExecRequest("cmd.exe", new[] { "/c", "exit", "0" }, Environment.SystemDirectory, null, false, false, false, 0);
                using (var stdout = new MemoryStream())
                using (var stderr = new MemoryStream()) {
                    int code = ExecClient.RunOverPipe(authPipe, req, null, null, stdout, stderr, registerCancelKey: false);
                    Assert(code == 1, "unauthorized caller was accepted");
                }
            }

            string detachPipe = "Annex.ExecDetach." + Guid.NewGuid().ToString("N");
            using (ExecServer.StartForTesting(detachPipe, _ => true, () => true, null)) {
                var req = new ExecRequest("cmd.exe", new[] { "/c", "exit", "0" }, Environment.SystemDirectory, null, detach: true, showWindow: false, forwardStdin: false, timeoutMs: 0);
                using (var stdout = new MemoryStream())
                using (var stderr = new MemoryStream()) {
                    int code = ExecClient.RunOverPipe(detachPipe, req, null, null, stdout, stderr, registerCancelKey: false);
                    Assert(code == 0, "detached launch failed with " + code.ToString(CultureInfo.InvariantCulture));
                }
            }
        });
    }
}
