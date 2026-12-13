using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Annex.Platform;

namespace Annex.Core
{
    enum ExecFrameKind : byte { Request = 1, Stdin = 2, StdinEof = 3, Cancel = 4, Stdout = 5, Stderr = 6, Exit = 7, Error = 8, Started = 9 }

    sealed class ExecFrame
    {
        public ExecFrameKind Kind { get; }
        public byte[] Payload { get; }
        public ExecFrame(ExecFrameKind kind, byte[] payload) { Kind = kind; Payload = payload ?? Array.Empty<byte>(); }
    }

    sealed class ExecRequest
    {
        public int Version { get; } = 1;
        public string Executable { get; }
        public string[] Arguments { get; }
        public string WorkingDirectory { get; }
        public Dictionary<string, string> Environment { get; }
        public bool Detach { get; }
        public bool ShowWindow { get; }
        public bool ForwardStdin { get; }
        public int TimeoutMs { get; }

        public ExecRequest(string executable, string[] arguments, string workingDirectory, Dictionary<string, string> environment,
            bool detach, bool showWindow, bool forwardStdin, int timeoutMs)
        {
            if (string.IsNullOrWhiteSpace(executable) || executable.IndexOf('\0') >= 0) throw new ArgumentException("Executable is required.", nameof(executable));
            if (workingDirectory != null && workingDirectory.IndexOf('\0') >= 0) throw new ArgumentException("Working directory contains a NUL character.", nameof(workingDirectory));
            if (timeoutMs < 0) throw new ArgumentOutOfRangeException(nameof(timeoutMs), "Timeout cannot be negative.");
            if (detach && timeoutMs > 0) throw new ArgumentException("Detached commands cannot specify a timeout.", nameof(timeoutMs));

            string[] argsCopy = arguments == null ? Array.Empty<string>() : (string[])arguments.Clone();
            foreach (string a in argsCopy) if (a == null || a.IndexOf('\0') >= 0) throw new ArgumentException("Command argument is invalid.", nameof(arguments));

            var envCopy = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (environment != null) {
                foreach (KeyValuePair<string, string> p in environment) {
                    if (string.IsNullOrEmpty(p.Key) || p.Key.IndexOf('\0') >= 0 || p.Key.IndexOf('=') >= 0) throw new ArgumentException("Invalid environment variable name.", nameof(environment));
                    if (p.Value == null || p.Value.IndexOf('\0') >= 0) throw new ArgumentException("Invalid environment variable value.", nameof(environment));
                    envCopy[p.Key] = p.Value;
                }
            }

            Executable = executable;
            Arguments = argsCopy;
            WorkingDirectory = workingDirectory ?? "";
            Environment = envCopy;
            Detach = detach;
            ShowWindow = showWindow;
            ForwardStdin = !detach && forwardStdin;
            TimeoutMs = timeoutMs;
        }
    }

    sealed class ExecParseResult
    {
        public ExecRequest Request { get; }
        public bool ShowHelp { get; }
        public string Error { get; }
        ExecParseResult(ExecRequest request, bool showHelp, string error) { Request = request; ShowHelp = showHelp; Error = error; }
        public static ExecParseResult Ok(ExecRequest request) => new ExecParseResult(request, false, null);
        public static ExecParseResult Help() => new ExecParseResult(null, true, null);
        public static ExecParseResult Fail(string error) => new ExecParseResult(null, false, error);
    }

    static class ExecArgs
    {
        public const string NoStdinEnvVar = "ANNEX_NO_STDIN";
        public const string UsageText =
            "Usage: Annex -exec [options] [--] <command> [args...]\r\n" +
            "       Annex exec  [options] [--] <command> [args...]\r\n\r\n" +
            "Runs a command inside the active Annex child desktop session and streams\r\n" +
            "stdout, stderr, stdin, and its exit code back to the caller.\r\n\r\n" +
            "Options:\r\n" +
            "  -C, --cwd <dir>       Working directory in the child session (default: current directory)\r\n" +
            "  -e, --env <K=V|K>     Set an environment variable (or forward K from the caller)\r\n" +
            "  -d, --detach          Start and return immediately without waiting or killing on exit\r\n" +
            "  -i, --stdin           Forward stdin even when not piped\r\n" +
            "      --no-stdin        Close child stdin immediately even when piped\r\n" +
            "      --show-window     Allow a console window to appear inside the child desktop\r\n" +
            "      --timeout <ms>    Terminate the command tree after <ms> milliseconds (exit 124)\r\n" +
            "  -h, --help            Show this help message\r\n";

        public static ExecParseResult Parse(string[] args, string defaultWorkingDirectory, Func<string, string> readEnv, bool stdinRedirected)
        {
            if (args == null || args.Length == 0) return ExecParseResult.Fail("Missing command. Run \"Annex -exec --help\" for usage.");

            string cwd = defaultWorkingDirectory ?? "";
            var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            bool detach = false, forceStdin = false, noStdin = false, showWindow = false;
            int timeoutMs = 0, index = 0;

            bool TryTake(string shortFlag, string longFlag, out string value, out string missingError, string desc)
            {
                value = null; missingError = null;
                string a = args[index] ?? "";
                if ((shortFlag != null && a == shortFlag) || a == longFlag) {
                    if (index + 1 >= args.Length) { missingError = "Option " + a + " requires " + desc + "."; return true; }
                    value = args[index + 1] ?? "";
                    index += 2;
                    return true;
                }
                if (a.StartsWith(longFlag + "=", StringComparison.Ordinal)) {
                    value = a.Substring(longFlag.Length + 1);
                    index++;
                    return true;
                }
                return false;
            }

            while (index < args.Length) {
                string arg = args[index] ?? "";
                if (arg == "--") { index++; break; }
                if (arg.Length < 2 || arg[0] != '-') break;

                if (arg == "-h" || arg == "--help") return ExecParseResult.Help();
                if (arg == "-d" || arg == "--detach") { detach = true; index++; continue; }
                if (arg == "-i" || arg == "--stdin") { forceStdin = true; index++; continue; }
                if (arg == "--no-stdin") { noStdin = true; index++; continue; }
                if (arg == "--show-window") { showWindow = true; index++; continue; }

                if (TryTake("-C", "--cwd", out string cwdVal, out string err, "a directory path")) {
                    if (err != null) return ExecParseResult.Fail(err);
                    cwd = cwdVal;
                    continue;
                }
                if (TryTake("-e", "--env", out string envVal, out err, "KEY=VALUE or KEY")) {
                    if (err != null) return ExecParseResult.Fail(err);
                    err = ApplyEnvSpec(envVal, readEnv, env);
                    if (err != null) return ExecParseResult.Fail(err);
                    continue;
                }
                if (TryTake(null, "--timeout", out string timeoutVal, out err, "a millisecond value")) {
                    if (err != null) return ExecParseResult.Fail(err);
                    if (!int.TryParse(timeoutVal, NumberStyles.None, CultureInfo.InvariantCulture, out timeoutMs) || timeoutMs <= 0)
                        return ExecParseResult.Fail("Invalid --timeout value: expected a positive integer number of milliseconds.");
                    continue;
                }
                return ExecParseResult.Fail("Unknown option: " + arg + ". Use -- before commands starting with '-'.");
            }

            if (forceStdin && noStdin) return ExecParseResult.Fail("Options --stdin and --no-stdin cannot be combined.");
            if (detach && timeoutMs > 0) return ExecParseResult.Fail("Options --detach and --timeout cannot be combined.");
            if (detach && forceStdin) return ExecParseResult.Fail("Options --detach and --stdin cannot be combined.");
            if (index >= args.Length) return ExecParseResult.Fail("Missing command. Run \"Annex -exec --help\" for usage.");

            string[] commandArgs = new string[args.Length - index - 1];
            Array.Copy(args, index + 1, commandArgs, 0, commandArgs.Length);
            try {
                return ExecParseResult.Ok(new ExecRequest(args[index], commandArgs, cwd, env, detach, showWindow, !detach && (forceStdin || (!noStdin && stdinRedirected)), timeoutMs));
            } catch (ArgumentException ex) { return ExecParseResult.Fail(ex.Message); }
        }

        static string ApplyEnvSpec(string spec, Func<string, string> readEnv, Dictionary<string, string> target)
        {
            if (string.IsNullOrEmpty(spec) || spec.IndexOf('\0') >= 0) return "Invalid environment specification.";
            int eq = spec.IndexOf('=');
            if (eq == 0) return "Environment variable name cannot be empty.";
            if (eq > 0) { target[spec.Substring(0, eq)] = spec.Substring(eq + 1); return null; }
            string inherited = readEnv != null ? readEnv(spec) : null;
            if (inherited != null) target[spec] = inherited;
            return null;
        }
    }

    static class ExecWire
    {
        public const int HeaderBytes = 5;
        public const int MaxFrameBytes = 1024 * 1024;
        public const int ChunkBytes = 8192;
        static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);

        static JavaScriptSerializer Serializer() => new JavaScriptSerializer { MaxJsonLength = MaxFrameBytes, RecursionLimit = 16 };

        public static byte[] EncodeRequest(ExecRequest request)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            string json;
            try { json = Serializer().Serialize(request); }
            catch (InvalidOperationException ex) { throw new InvalidDataException("Exec request is too large.", ex); }
            byte[] bytes = Utf8.GetBytes(json);
            if (bytes.Length > MaxFrameBytes) throw new InvalidDataException("Exec request exceeds frame size limit.");
            return bytes;
        }

        public static ExecRequest DecodeRequest(byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0 || bytes.Length > MaxFrameBytes) throw new InvalidDataException("Invalid exec request size.");
            string json;
            try { json = Utf8.GetString(bytes); }
            catch (DecoderFallbackException ex) { throw new InvalidDataException("Invalid UTF-8 in exec request.", ex); }

            IDictionary<string, object> data;
            try { data = Serializer().DeserializeObject(json) as IDictionary<string, object>; }
            catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException) { throw new InvalidDataException("Malformed exec request.", ex); }
            if (data == null) throw new InvalidDataException("Exec request must be a JSON object.");
            if (ReadInt(data, "Version") != 1) throw new InvalidDataException("Unsupported exec protocol version.");

            try {
                return new ExecRequest(
                    ReadString(data, "Executable", 32768),
                    ReadStringArray(data, "Arguments"),
                    ReadString(data, "WorkingDirectory", 32768),
                    ReadStringMap(data, "Environment"),
                    ReadBool(data, "Detach"),
                    ReadBool(data, "ShowWindow"),
                    ReadBool(data, "ForwardStdin"),
                    ReadInt(data, "TimeoutMs"));
            } catch (ArgumentException ex) { throw new InvalidDataException(ex.Message, ex); }
        }

        public static byte[] EncodeInt32(int value) => BitConverter.GetBytes(value);

        public static int DecodeInt32(byte[] bytes) =>
            bytes != null && bytes.Length == 4 ? BitConverter.ToInt32(bytes, 0) : throw new InvalidDataException("Expected 4-byte integer payload.");

        public static byte[] EncodeText(string text)
        {
            byte[] bytes = Utf8.GetBytes(text ?? "");
            if (bytes.Length > MaxFrameBytes) throw new InvalidDataException("Text payload exceeds frame size limit.");
            return bytes;
        }

        public static string DecodeText(byte[] bytes)
        {
            try { return Utf8.GetString(bytes ?? Array.Empty<byte>()); }
            catch (DecoderFallbackException ex) { throw new InvalidDataException("Invalid UTF-8 frame payload.", ex); }
        }

        public static async Task WriteFrameAsync(Stream stream, SemaphoreSlim gate, ExecFrameKind kind, byte[] payload, int offset, int count, CancellationToken cancellationToken)
        {
            if (count < 0 || count > MaxFrameBytes) throw new InvalidDataException("Invalid exec frame length.");
            byte[] packet = new byte[HeaderBytes + count];
            packet[0] = (byte)kind;
            Buffer.BlockCopy(BitConverter.GetBytes(count), 0, packet, 1, 4);
            if (count > 0) Buffer.BlockCopy(payload, offset, packet, HeaderBytes, count);

            await gate.WaitAsync(cancellationToken);
            try {
                await stream.WriteAsync(packet, 0, packet.Length, cancellationToken);
                await stream.FlushAsync(cancellationToken);
            } finally { gate.Release(); }
        }

        public static Task WriteFrameAsync(Stream stream, SemaphoreSlim gate, ExecFrameKind kind, byte[] payload, CancellationToken cancellationToken)
        {
            byte[] data = payload ?? Array.Empty<byte>();
            return WriteFrameAsync(stream, gate, kind, data, 0, data.Length, cancellationToken);
        }

        static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, bool allowEofAtStart, string truncatedMessage, CancellationToken ct)
        {
            int offset = 0;
            while (offset < buffer.Length) {
                int read = await stream.ReadAsync(buffer, offset, buffer.Length - offset, ct);
                if (read == 0) {
                    if (allowEofAtStart && offset == 0) return false;
                    throw new EndOfStreamException(truncatedMessage);
                }
                offset += read;
            }
            return true;
        }

        public static async Task<ExecFrame> ReadFrameAsync(Stream stream, CancellationToken cancellationToken)
        {
            byte[] header = new byte[HeaderBytes];
            if (!await ReadExactAsync(stream, header, true, "Truncated exec frame header.", cancellationToken)) return null;
            ExecFrameKind kind = (ExecFrameKind)header[0];
            if (!Enum.IsDefined(typeof(ExecFrameKind), kind)) throw new InvalidDataException("Unknown exec frame type.");
            int length = BitConverter.ToInt32(header, 1);
            if (length < 0 || length > MaxFrameBytes) throw new InvalidDataException("Invalid exec frame length.");
            byte[] payload = length == 0 ? Array.Empty<byte>() : new byte[length];
            if (length > 0) await ReadExactAsync(stream, payload, false, "Truncated exec frame payload.", cancellationToken);
            return new ExecFrame(kind, payload);
        }

        static int ReadInt(IDictionary<string, object> d, string k) =>
            d.TryGetValue(k, out object v) && v is int n ? n : throw new InvalidDataException("Invalid exec integer field: " + k);

        static bool ReadBool(IDictionary<string, object> d, string k) =>
            !d.TryGetValue(k, out object v) ? false : v is bool b ? b : throw new InvalidDataException("Invalid exec boolean field: " + k);

        static string ReadString(IDictionary<string, object> d, string k, int max)
        {
            if (!d.TryGetValue(k, out object v) || v == null) return "";
            if (!(v is string s) || s.Length > max || s.IndexOf('\0') >= 0) throw new InvalidDataException("Invalid exec string field: " + k);
            return s;
        }

        static string[] ReadStringArray(IDictionary<string, object> d, string k)
        {
            if (!d.TryGetValue(k, out object v) || v == null) return Array.Empty<string>();
            if (!(v is object[] items)) throw new InvalidDataException("Invalid exec array field: " + k);
            string[] result = new string[items.Length];
            for (int i = 0; i < items.Length; i++) {
                if (!(items[i] is string s) || s.IndexOf('\0') >= 0) throw new InvalidDataException("Invalid exec argument item.");
                result[i] = s;
            }
            return result;
        }

        static Dictionary<string, string> ReadStringMap(IDictionary<string, object> d, string k)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!d.TryGetValue(k, out object v) || v == null) return result;
            if (!(v is IDictionary<string, object> map)) throw new InvalidDataException("Invalid exec map field: " + k);
            foreach (KeyValuePair<string, object> p in map) {
                if (!(p.Value is string s) || s.IndexOf('\0') >= 0) throw new InvalidDataException("Invalid exec environment value for " + p.Key);
                result[p.Key] = s;
            }
            return result;
        }
    }

    static class ExecProcess
    {
        static readonly string[] DefaultPathExt = { ".COM", ".EXE", ".BAT", ".CMD" };

        public static string ResolveExecutable(string executable, string workingDirectory, IDictionary<string, string> envOverrides, Func<string, string> readEnv)
        {
            if (string.IsNullOrWhiteSpace(executable)) return executable;
            string[] extensions = ParsePathExt(EffectiveEnv("PATHEXT", envOverrides, readEnv));
            if (executable.IndexOf('\\') >= 0 || executable.IndexOf('/') >= 0) {
                string baseCandidate = Path.IsPathRooted(executable) || string.IsNullOrEmpty(workingDirectory)
                    ? Path.GetFullPath(executable) : Path.GetFullPath(Path.Combine(workingDirectory, executable));
                return ProbeFile(baseCandidate, extensions) ?? baseCandidate;
            }
            string pathVar = EffectiveEnv("PATH", envOverrides, readEnv);
            if (!string.IsNullOrEmpty(pathVar)) {
                foreach (string rawEntry in pathVar.Split(';')) {
                    string dir = rawEntry.Trim().Trim('"');
                    if (dir.Length == 0) continue;
                    string candidate;
                    try { candidate = Path.Combine(dir, executable); } catch (ArgumentException) { continue; }
                    string found = ProbeFile(candidate, extensions);
                    if (found != null) return found;
                }
            }
            return executable;
        }

        // cmd parses the tail after /C or /K itself. CRT quoting of the switches
        // turns their closing quote into the first character of the command.
        static string CommandArguments(string[] args)
        {
            for (int i = 0; i < args.Length; i++) {
                string option = args[i];
                if (!option.StartsWith("/", StringComparison.Ordinal) || option.IndexOfAny(" \t\"&|<>^".ToCharArray()) >= 0)
                    break;
                if (!option.Equals("/c", StringComparison.OrdinalIgnoreCase) && !option.Equals("/k", StringComparison.OrdinalIgnoreCase))
                    continue;

                string switches = string.Join(" ", args, 0, i + 1);
                if (i + 2 == args.Length)
                    return switches + " \"" + args[i + 1] + "\"";

                var command = new StringBuilder(switches);
                for (int j = i + 1; j < args.Length; j++) {
                    string token = args[j];
                    bool quote = token.Length == 0 || token.IndexOfAny(" \t\"&|<>()^".ToCharArray()) >= 0;
                    command.Append(' ').Append(quote ? NativeArguments.Quote(token) : token);
                }
                return command.ToString();
            }
            return NativeArguments.Join(args);
        }

        public static ProcessStartInfo BuildStartInfo(ExecRequest request, Func<string, string> readEnv)
        {
            if (!string.IsNullOrEmpty(request.WorkingDirectory) && !Directory.Exists(request.WorkingDirectory))
                throw new DirectoryNotFoundException("Working directory does not exist: " + request.WorkingDirectory);

            string resolved = ResolveExecutable(request.Executable, request.WorkingDirectory, request.Environment, readEnv);
            string joinedArgs = Path.GetFileName(resolved).Equals("cmd.exe", StringComparison.OrdinalIgnoreCase)
                ? CommandArguments(request.Arguments) : NativeArguments.Join(request.Arguments);
            string ext = Path.GetExtension(resolved);
            bool isBatch = string.Equals(ext, ".cmd", StringComparison.OrdinalIgnoreCase) || string.Equals(ext, ".bat", StringComparison.OrdinalIgnoreCase);
            string fileName = isBatch ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : resolved;
            string arguments = isBatch ? "/d /s /c \"" + NativeArguments.Quote(resolved) + (joinedArgs.Length > 0 ? " " + joinedArgs : "") + "\"" : joinedArgs;

            var start = new ProcessStartInfo(fileName, arguments) {
                UseShellExecute = false,
                CreateNoWindow = !request.ShowWindow,
                WindowStyle = request.ShowWindow ? ProcessWindowStyle.Normal : ProcessWindowStyle.Hidden,
                RedirectStandardInput = !request.Detach,
                RedirectStandardOutput = !request.Detach,
                RedirectStandardError = !request.Detach,
            };
            if (!string.IsNullOrEmpty(request.WorkingDirectory)) start.WorkingDirectory = request.WorkingDirectory;
            foreach (KeyValuePair<string, string> pair in request.Environment) start.EnvironmentVariables[pair.Key] = pair.Value;
            return start;
        }

        static string ProbeFile(string basePath, string[] extensions)
        {
            try {
                if (Path.HasExtension(basePath) && File.Exists(basePath)) return basePath;
                foreach (string ext in extensions) if (File.Exists(basePath + ext)) return basePath + ext;
                if (File.Exists(basePath)) return basePath;
            } catch (Exception ex) when (ex is ArgumentException || ex is IOException || ex is UnauthorizedAccessException) { }
            return null;
        }

        static string EffectiveEnv(string name, IDictionary<string, string> overrides, Func<string, string> readEnv) =>
            overrides != null && overrides.TryGetValue(name, out string value) ? value : readEnv?.Invoke(name);

        static string[] ParsePathExt(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return DefaultPathExt;
            var list = new List<string>();
            foreach (string part in raw.Split(';')) { string t = part.Trim(); if (t.Length > 0 && t[0] == '.') list.Add(t); }
            return list.Count > 0 ? list.ToArray() : DefaultPathExt;
        }
    }

    sealed class ExecServer : IDisposable
    {
        readonly string pipeName;
        readonly PipeSecurity security;
        readonly Func<NamedPipeServerStream, bool> authorize;
        readonly Func<bool> isActiveSession;
        readonly Action<string> log;
        readonly CancellationTokenSource stop = new CancellationTokenSource();
        readonly Thread acceptThread;
        int disposed;

        ExecServer(string pipeName, PipeSecurity security, Func<NamedPipeServerStream, bool> authorize, Func<bool> isActiveSession, Action<string> log)
        {
            this.pipeName = pipeName; this.security = security; this.authorize = authorize; this.isActiveSession = isActiveSession; this.log = log;
            acceptThread = new Thread(AcceptLoop) { IsBackground = true, Name = "AnnexExecAccept" };
            acceptThread.Start();
        }

        public static ExecServer Start(string pipeName, PipeSecurity security, string expectedExecutablePath, int serverSession, Func<bool> isChild, Action<string> log) =>
            new ExecServer(pipeName, security, pipe => PeerIdentity.VerifyClient(pipe, expectedExecutablePath, serverSession), isChild, log);

        internal static ExecServer StartForTesting(string pipeName, Func<NamedPipeServerStream, bool> authorize, Func<bool> isActiveSession, Action<string> log) =>
            new ExecServer(pipeName, null, authorize, isActiveSession, log);

        void AcceptLoop()
        {
            while (!stop.IsCancellationRequested) {
                NamedPipeServerStream pipe = null;
                try {
                    pipe = security != null
                        ? new NamedPipeServerStream(pipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 65536, 65536, security)
                        : new NamedPipeServerStream(pipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 65536, 65536);
                    pipe.WaitForConnectionAsync(stop.Token).GetAwaiter().GetResult();
                    NamedPipeServerStream connected = pipe;
                    pipe = null;
                    _ = Task.Run(() => HandleConnectionAsync(connected));
                } catch (OperationCanceledException) {
                    pipe?.Dispose();
                    break;
                } catch (Exception ex) {
                    pipe?.Dispose();
                    if (stop.IsCancellationRequested) break;
                    log?.Invoke("exec accept failed: " + ex.Message);
                    Thread.Sleep(250);
                }
            }
        }

        async Task HandleConnectionAsync(NamedPipeServerStream pipe)
        {
            using (pipe)
            using (var writeGate = new SemaphoreSlim(1, 1)) {
                try {
                    if (authorize != null && !authorize(pipe))
                        throw new UnauthorizedAccessException("Only this install's Annex executable in a parent session may run commands here.");
                    if (isActiveSession != null && !isActiveSession()) {
                        await TrySendErrorAndExitAsync(pipe, writeGate, "This Annex helper is not running inside the active child desktop session.", 1);
                        return;
                    }
                    ExecFrame first;
                    using (var headerCts = CancellationTokenSource.CreateLinkedTokenSource(stop.Token)) {
                        headerCts.CancelAfter(5000);
                        first = await ExecWire.ReadFrameAsync(pipe, headerCts.Token);
                    }
                    if (first == null) return;
                    if (first.Kind != ExecFrameKind.Request) {
                        await TrySendErrorAndExitAsync(pipe, writeGate, "Expected exec request frame.", 2);
                        return;
                    }
                    await RunRequestAsync(pipe, writeGate, ExecWire.DecodeRequest(first.Payload));
                } catch (Exception ex) {
                    log?.Invoke("exec connection failed: " + ex.Message);
                    await TrySendErrorAndExitAsync(pipe, writeGate, ex.Message, 1);
                }
            }
        }

        async Task RunRequestAsync(NamedPipeServerStream pipe, SemaphoreSlim writeGate, ExecRequest request)
        {
            ProcessStartInfo start;
            try { start = ExecProcess.BuildStartInfo(request, Environment.GetEnvironmentVariable); }
            catch (Exception ex) { await TrySendErrorAndExitAsync(pipe, writeGate, ex.Message, 1); return; }

            if (request.Detach) {
                try {
                    using (Process detached = Process.Start(start)) {
                        if (detached == null) { await TrySendErrorAndExitAsync(pipe, writeGate, "Windows did not return a process handle.", 1); return; }
                        await ExecWire.WriteFrameAsync(pipe, writeGate, ExecFrameKind.Started, ExecWire.EncodeInt32(detached.Id), stop.Token);
                        await ExecWire.WriteFrameAsync(pipe, writeGate, ExecFrameKind.Exit, ExecWire.EncodeInt32(0), stop.Token);
                    }
                } catch (Exception ex) { await TrySendErrorAndExitAsync(pipe, writeGate, ex.Message, 1); }
                return;
            }

            using (Win32.SafeJobHandle job = Win32.CreateKillOnCloseJob())
            using (var process = new Process { StartInfo = start, EnableRaisingEvents = true })
            using (var runCts = CancellationTokenSource.CreateLinkedTokenSource(stop.Token)) {
                var exitTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                var abortTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                int timedOut = 0, canceled = 0, disconnected = 0;

                process.Exited += delegate { try { exitTcs.TrySetResult(process.ExitCode); } catch { exitTcs.TrySetResult(1); } };
                try {
                    if (!process.Start()) { await TrySendErrorAndExitAsync(pipe, writeGate, "Windows did not return a process handle.", 1); return; }
                } catch (Exception ex) { await TrySendErrorAndExitAsync(pipe, writeGate, ex.Message, 1); return; }

                if (job != null) { try { Win32.AssignProcessToJobObject(job, process.Handle); } catch (InvalidOperationException) { } }
                if (process.HasExited) { try { exitTcs.TrySetResult(process.ExitCode); } catch { exitTcs.TrySetResult(1); } }
                await ExecWire.WriteFrameAsync(pipe, writeGate, ExecFrameKind.Started, ExecWire.EncodeInt32(process.Id), runCts.Token);
                if (!request.ForwardStdin) { try { process.StandardInput.Close(); } catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException) { } }

                void KillTree()
                {
                    if (job != null && !job.IsClosed && !job.IsInvalid) { try { Win32.TerminateJobObject(job, 130); } catch { } }
                    try { if (!process.HasExited) process.Kill(); } catch { }
                }

                Timer timeoutTimer = request.TimeoutMs > 0 ? new Timer(delegate {
                    if (!exitTcs.Task.IsCompleted && Interlocked.Exchange(ref timedOut, 1) == 0) { KillTree(); abortTcs.TrySetResult(true); }
                }, null, request.TimeoutMs, Timeout.Infinite) : null;

                Task stdoutPump = PumpOutputAsync(process.StandardOutput.BaseStream, pipe, writeGate, ExecFrameKind.Stdout, runCts.Token);
                Task stderrPump = PumpOutputAsync(process.StandardError.BaseStream, pipe, writeGate, ExecFrameKind.Stderr, runCts.Token);
                Task controlPump = PumpControlAsync(pipe, process, request.ForwardStdin,
                    () => { Interlocked.Exchange(ref canceled, 1); KillTree(); abortTcs.TrySetResult(true); },
                    () => { Interlocked.Exchange(ref disconnected, 1); KillTree(); abortTcs.TrySetResult(true); },
                    runCts.Token);

                try {
                    await Task.WhenAny(exitTcs.Task, abortTcs.Task);
                    if (Volatile.Read(ref disconnected) != 0) { runCts.Cancel(); return; }
                    if (Volatile.Read(ref timedOut) != 0 || Volatile.Read(ref canceled) != 0)
                        await Task.WhenAny(exitTcs.Task, Task.Delay(2000));
                    await Task.WhenAny(Task.WhenAll(stdoutPump, stderrPump), Task.Delay(3000));

                    if (Volatile.Read(ref timedOut) != 0)
                        await TrySendErrorAndExitAsync(pipe, writeGate, "Command timed out after " + request.TimeoutMs.ToString(CultureInfo.InvariantCulture) + " ms.", 124);
                    else if (Volatile.Read(ref canceled) != 0)
                        await ExecWire.WriteFrameAsync(pipe, writeGate, ExecFrameKind.Exit, ExecWire.EncodeInt32(130), CancellationToken.None);
                    else
                        await ExecWire.WriteFrameAsync(pipe, writeGate, ExecFrameKind.Exit, ExecWire.EncodeInt32(exitTcs.Task.IsCompleted ? exitTcs.Task.Result : 1), CancellationToken.None);

                    await Task.WhenAny(controlPump, Task.Delay(500));
                } finally {
                    timeoutTimer?.Dispose();
                    runCts.Cancel();
                    KillTree();
                    foreach (Task t in new[] { stdoutPump, stderrPump, controlPump })
                        _ = t.ContinueWith(x => GC.KeepAlive(x.Exception), CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                }
            }
        }

        static async Task PumpOutputAsync(Stream source, Stream pipe, SemaphoreSlim writeGate, ExecFrameKind kind, CancellationToken ct)
        {
            byte[] buffer = new byte[ExecWire.ChunkBytes];
            try {
                for (;;) {
                    int read = await source.ReadAsync(buffer, 0, buffer.Length, ct);
                    if (read <= 0) break;
                    await ExecWire.WriteFrameAsync(pipe, writeGate, kind, buffer, 0, read, ct);
                }
            } catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException || ex is OperationCanceledException) { }
        }

        static async Task PumpControlAsync(Stream pipe, Process process, bool forwardStdin, Action onCancel, Action onDisconnect, CancellationToken ct)
        {
            try {
                for (;;) {
                    ExecFrame frame = await ExecWire.ReadFrameAsync(pipe, ct);
                    if (frame == null) { onDisconnect(); return; }
                    if (frame.Kind == ExecFrameKind.Stdin && forwardStdin && frame.Payload.Length > 0) {
                        try {
                            await process.StandardInput.BaseStream.WriteAsync(frame.Payload, 0, frame.Payload.Length, ct);
                            await process.StandardInput.BaseStream.FlushAsync(ct);
                        } catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException) { }
                    } else if (frame.Kind == ExecFrameKind.StdinEof) {
                        try { process.StandardInput.Close(); } catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException) { }
                    } else if (frame.Kind == ExecFrameKind.Cancel) {
                        onCancel();
                        return;
                    }
                }
            } catch (IOException) { onDisconnect(); }
            catch (Exception ex) when (ex is OperationCanceledException || ex is ObjectDisposedException) { }
        }

        static async Task TrySendErrorAndExitAsync(Stream pipe, SemaphoreSlim writeGate, string message, int exitCode)
        {
            try {
                await ExecWire.WriteFrameAsync(pipe, writeGate, ExecFrameKind.Error, ExecWire.EncodeText(message ?? "Command execution failed."), CancellationToken.None);
                await ExecWire.WriteFrameAsync(pipe, writeGate, ExecFrameKind.Exit, ExecWire.EncodeInt32(exitCode), CancellationToken.None);
            } catch { }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            stop.Cancel();
            try { using (var poke = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous)) poke.Connect(100); } catch { }
            acceptThread.Join(1000);
            stop.Dispose();
        }
    }

    static class ExecClient
    {
        public static int Run(string baseDirectory, string expectedExecutablePath, string[] args)
        {
            bool stdinRedirected = Console.IsInputRedirected
                && !string.Equals(Environment.GetEnvironmentVariable(ExecArgs.NoStdinEnvVar), "1", StringComparison.Ordinal);
            ExecParseResult parsed = ExecArgs.Parse(args, Environment.CurrentDirectory, Environment.GetEnvironmentVariable, stdinRedirected);
            if (parsed.ShowHelp) { Console.Write(ExecArgs.UsageText); return 0; }
            if (parsed.Error != null) { Console.Error.WriteLine(parsed.Error); return 2; }

            bool found = Win32.WTSGetChildSessionId(out uint childSession);
            if (!found || !PeerIdentity.IsTarget(childSession, (uint)NativeProcess.CurrentSession(), Win32.WTSGetActiveConsoleSessionId())) {
                Console.Error.WriteLine("No active Annex child desktop session was found. Start the Annex desktop first.");
                return 1;
            }

            string pipeName = PipeIdentity.ExecName(baseDirectory, Win32.CurrentUserSid.Value, childSession);
            using (Stream stdout = Console.OpenStandardOutput())
            using (Stream stderr = Console.OpenStandardError()) {
                return RunOverPipe(pipeName, parsed.Request, pipe => {
                    if (!PeerIdentity.VerifyServer(pipe, expectedExecutablePath, childSession))
                        throw new UnauthorizedAccessException("The Annex helper executable or session does not match.");
                }, parsed.Request.ForwardStdin ? Console.OpenStandardInput() : null, stdout, stderr, registerCancelKey: true);
            }
        }

        internal static int RunOverPipe(string pipeName, ExecRequest request, Action<NamedPipeClientStream> verifyServer,
            Stream stdin, Stream stdout, Stream stderr, bool registerCancelKey)
        {
            try {
                using (var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification))
                using (var writeGate = new SemaphoreSlim(1, 1))
                using (var done = new CancellationTokenSource()) {
                    try { pipe.Connect(3000); }
                    catch (TimeoutException) {
                        WriteErrorLine(stderr, "Could not connect to the Annex child helper exec pipe. If you updated Annex.exe, use End session then Start desktop to load the current helper.");
                        return 1;
                    }
                    verifyServer?.Invoke(pipe);

                    int canceled = 0;
                    ConsoleCancelEventHandler cancelHandler = (sender, e) => {
                        e.Cancel = true;
                        if (Interlocked.Exchange(ref canceled, 1) != 0) return;
                        try { ExecWire.WriteFrameAsync(pipe, writeGate, ExecFrameKind.Cancel, Array.Empty<byte>(), CancellationToken.None).Wait(500); } catch { }
                        done.Cancel();
                        try { pipe.Dispose(); } catch { }
                    };
                    if (registerCancelKey) Console.CancelKeyPress += cancelHandler;

                    try {
                        ExecWire.WriteFrameAsync(pipe, writeGate, ExecFrameKind.Request, ExecWire.EncodeRequest(request), done.Token).GetAwaiter().GetResult();
                        if (request.ForwardStdin && stdin != null)
                            new Thread(() => PumpStdin(stdin, pipe, writeGate, done.Token)) { IsBackground = true, Name = "AnnexExecStdin" }.Start();

                        for (;;) {
                            ExecFrame frame = ExecWire.ReadFrameAsync(pipe, done.Token).GetAwaiter().GetResult();
                            if (frame == null) {
                                if (Volatile.Read(ref canceled) != 0) return 130;
                                WriteErrorLine(stderr, "The Annex child helper disconnected before the command exited.");
                                return 1;
                            }
                            if (frame.Kind == ExecFrameKind.Stdout && frame.Payload.Length > 0) { stdout.Write(frame.Payload, 0, frame.Payload.Length); stdout.Flush(); }
                            else if (frame.Kind == ExecFrameKind.Stderr && frame.Payload.Length > 0) { stderr.Write(frame.Payload, 0, frame.Payload.Length); stderr.Flush(); }
                            else if (frame.Kind == ExecFrameKind.Error) WriteErrorLine(stderr, ExecWire.DecodeText(frame.Payload));
                            else if (frame.Kind == ExecFrameKind.Exit) { stdout.Flush(); stderr.Flush(); return ExecWire.DecodeInt32(frame.Payload); }
                        }
                    } catch (Exception ex) when (ex is OperationCanceledException || ex is ObjectDisposedException) {
                        return Volatile.Read(ref canceled) != 0 ? 130 : 1;
                    } finally {
                        done.Cancel();
                        if (registerCancelKey) Console.CancelKeyPress -= cancelHandler;
                    }
                }
            } catch (Exception ex) { WriteErrorLine(stderr, ex.Message); return 1; }
        }

        static void PumpStdin(Stream stdin, Stream pipe, SemaphoreSlim writeGate, CancellationToken ct)
        {
            byte[] buffer = new byte[ExecWire.ChunkBytes];
            try {
                for (;;) {
                    int read = stdin.Read(buffer, 0, buffer.Length);
                    if (ct.IsCancellationRequested) return;
                    if (read <= 0) {
                        ExecWire.WriteFrameAsync(pipe, writeGate, ExecFrameKind.StdinEof, Array.Empty<byte>(), ct).GetAwaiter().GetResult();
                        return;
                    }
                    ExecWire.WriteFrameAsync(pipe, writeGate, ExecFrameKind.Stdin, buffer, 0, read, ct).GetAwaiter().GetResult();
                }
            } catch { }
        }

        static void WriteErrorLine(Stream stderr, string message)
        {
            if (stderr == null) return;
            byte[] bytes = Encoding.UTF8.GetBytes((message ?? "") + Environment.NewLine);
            stderr.Write(bytes, 0, bytes.Length);
            stderr.Flush();
        }
    }
}
