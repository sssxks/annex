using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Annex.Platform;

namespace Annex.Core
{
    enum ExecFrameKind : byte
    {
        Request = 1,
        Stdin = 2,
        StdinEof = 3,
        Cancel = 4,
        Stdout = 5,
        Stderr = 6,
        Exit = 7,
        Error = 8,
        Started = 9,
    }

    sealed class ExecFrame
    {
        public ExecFrameKind Kind { get; }
        public byte[] Payload { get; }

        public ExecFrame(ExecFrameKind kind, byte[] payload)
        {
            Kind = kind;
            Payload = payload ?? Array.Empty<byte>();
        }
    }

    sealed class ExecRequest
    {
        public int Version { get; }
        public string Executable { get; }
        public string[] Arguments { get; }
        public string WorkingDirectory { get; }
        public Dictionary<string, string> Environment { get; }
        public bool Detach { get; }
        public bool ShowWindow { get; }
        public bool ForwardStdin { get; }
        public int TimeoutMs { get; }

        public ExecRequest(
            string executable,
            string[] arguments,
            string workingDirectory,
            Dictionary<string, string> environment,
            bool detach,
            bool showWindow,
            bool forwardStdin,
            int timeoutMs)
        {
            if (string.IsNullOrWhiteSpace(executable) || executable.IndexOf('\0') >= 0)
                throw new ArgumentException("Executable is required.", nameof(executable));
            if (workingDirectory != null && workingDirectory.IndexOf('\0') >= 0)
                throw new ArgumentException("Working directory contains a NUL character.", nameof(workingDirectory));
            if (timeoutMs < 0)
                throw new ArgumentOutOfRangeException(nameof(timeoutMs), "Timeout cannot be negative.");
            if (detach && timeoutMs > 0)
                throw new ArgumentException("Detached commands cannot specify a timeout.", nameof(timeoutMs));

            string[] argsCopy = arguments == null ? Array.Empty<string>() : (string[])arguments.Clone();
            for (int i = 0; i < argsCopy.Length; i++) {
                if (argsCopy[i] == null || argsCopy[i].IndexOf('\0') >= 0)
                    throw new ArgumentException("Command argument is invalid.", nameof(arguments));
            }

            var envCopy = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (environment != null) {
                foreach (KeyValuePair<string, string> pair in environment) {
                    if (string.IsNullOrEmpty(pair.Key) || pair.Key.IndexOf('\0') >= 0 || pair.Key.IndexOf('=') >= 0)
                        throw new ArgumentException("Invalid environment variable name.", nameof(environment));
                    if (pair.Value == null || pair.Value.IndexOf('\0') >= 0)
                        throw new ArgumentException("Invalid environment variable value.", nameof(environment));
                    envCopy[pair.Key] = pair.Value;
                }
            }

            Version = 1;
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

        ExecParseResult(ExecRequest request, bool showHelp, string error)
        {
            Request = request;
            ShowHelp = showHelp;
            Error = error;
        }

        public static ExecParseResult Ok(ExecRequest request) { return new ExecParseResult(request, false, null); }
        public static ExecParseResult Help() { return new ExecParseResult(null, true, null); }
        public static ExecParseResult Fail(string error) { return new ExecParseResult(null, false, error); }
    }

    static class ExecArgs
    {
        public const string NoStdinEnvVar = "ANNEX_NO_STDIN";

        public const string UsageText =
            "Usage: Annex -exec [options] [--] <command> [args...]\r\n" +
            "       Annex exec  [options] [--] <command> [args...]\r\n" +
            "\r\n" +
            "Runs a command inside the active Annex child desktop session and streams\r\n" +
            "stdout, stderr, stdin, and its exit code back to the caller.\r\n" +
            "\r\n" +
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
            if (args == null || args.Length == 0)
                return ExecParseResult.Fail("Missing command. Run \"Annex -exec --help\" for usage.");

            string cwd = defaultWorkingDirectory ?? "";
            var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            bool detach = false;
            bool forceStdin = false;
            bool noStdin = false;
            bool showWindow = false;
            int timeoutMs = 0;

            int index = 0;
            while (index < args.Length) {
                string arg = args[index] ?? "";
                if (arg == "--") {
                    index++;
                    break;
                }
                if (arg.Length < 2 || arg[0] != '-')
                    break;

                if (arg == "-h" || arg == "--help")
                    return ExecParseResult.Help();
                if (arg == "-d" || arg == "--detach") {
                    detach = true;
                    index++;
                    continue;
                }
                if (arg == "-i" || arg == "--stdin") {
                    forceStdin = true;
                    index++;
                    continue;
                }
                if (arg == "--no-stdin") {
                    noStdin = true;
                    index++;
                    continue;
                }
                if (arg == "--show-window") {
                    showWindow = true;
                    index++;
                    continue;
                }
                if (arg == "-C" || arg == "--cwd") {
                    if (index + 1 >= args.Length) return ExecParseResult.Fail("Option " + arg + " requires a directory path.");
                    cwd = args[index + 1] ?? "";
                    index += 2;
                    continue;
                }
                if (arg.StartsWith("--cwd=", StringComparison.Ordinal)) {
                    cwd = arg.Substring("--cwd=".Length);
                    index++;
                    continue;
                }
                if (arg == "-e" || arg == "--env") {
                    if (index + 1 >= args.Length) return ExecParseResult.Fail("Option " + arg + " requires KEY=VALUE or KEY.");
                    string err = ApplyEnvSpec(args[index + 1] ?? "", readEnv, env);
                    if (err != null) return ExecParseResult.Fail(err);
                    index += 2;
                    continue;
                }
                if (arg.StartsWith("--env=", StringComparison.Ordinal)) {
                    string err = ApplyEnvSpec(arg.Substring("--env=".Length), readEnv, env);
                    if (err != null) return ExecParseResult.Fail(err);
                    index++;
                    continue;
                }
                if (arg == "--timeout") {
                    if (index + 1 >= args.Length) return ExecParseResult.Fail("Option --timeout requires a millisecond value.");
                    if (!TryParseTimeout(args[index + 1], out timeoutMs))
                        return ExecParseResult.Fail("Invalid --timeout value: expected a positive integer number of milliseconds.");
                    index += 2;
                    continue;
                }
                if (arg.StartsWith("--timeout=", StringComparison.Ordinal)) {
                    if (!TryParseTimeout(arg.Substring("--timeout=".Length), out timeoutMs))
                        return ExecParseResult.Fail("Invalid --timeout value: expected a positive integer number of milliseconds.");
                    index++;
                    continue;
                }

                return ExecParseResult.Fail("Unknown option: " + arg + ". Use -- before commands starting with '-'.");
            }

            if (forceStdin && noStdin)
                return ExecParseResult.Fail("Options --stdin and --no-stdin cannot be combined.");
            if (detach && timeoutMs > 0)
                return ExecParseResult.Fail("Options --detach and --timeout cannot be combined.");
            if (detach && forceStdin)
                return ExecParseResult.Fail("Options --detach and --stdin cannot be combined.");
            if (index >= args.Length)
                return ExecParseResult.Fail("Missing command. Run \"Annex -exec --help\" for usage.");

            string executable = args[index];
            string[] commandArgs = new string[args.Length - index - 1];
            Array.Copy(args, index + 1, commandArgs, 0, commandArgs.Length);

            bool forwardStdin = !detach && (forceStdin || (!noStdin && stdinRedirected));
            try {
                return ExecParseResult.Ok(new ExecRequest(executable, commandArgs, cwd, env, detach, showWindow, forwardStdin, timeoutMs));
            }
            catch (ArgumentException ex) {
                return ExecParseResult.Fail(ex.Message);
            }
        }

        static bool TryParseTimeout(string raw, out int timeoutMs)
        {
            return int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out timeoutMs) && timeoutMs > 0;
        }

        static string ApplyEnvSpec(string spec, Func<string, string> readEnv, Dictionary<string, string> target)
        {
            if (string.IsNullOrEmpty(spec) || spec.IndexOf('\0') >= 0)
                return "Invalid environment specification.";
            int eq = spec.IndexOf('=');
            if (eq == 0)
                return "Environment variable name cannot be empty.";
            if (eq > 0) {
                string key = spec.Substring(0, eq);
                string value = spec.Substring(eq + 1);
                target[key] = value;
                return null;
            }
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

        static JavaScriptSerializer Serializer()
        {
            return new JavaScriptSerializer { MaxJsonLength = MaxFrameBytes, RecursionLimit = 16 };
        }

        public static byte[] EncodeRequest(ExecRequest request)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            var payload = new Dictionary<string, object>(StringComparer.Ordinal) {
                { "Version", request.Version },
                { "Executable", request.Executable },
                { "Arguments", request.Arguments },
                { "WorkingDirectory", request.WorkingDirectory },
                { "Environment", request.Environment },
                { "Detach", request.Detach },
                { "ShowWindow", request.ShowWindow },
                { "ForwardStdin", request.ForwardStdin },
                { "TimeoutMs", request.TimeoutMs },
            };
            string json;
            try { json = Serializer().Serialize(payload); }
            catch (InvalidOperationException ex) { throw new InvalidDataException("Exec request is too large.", ex); }
            byte[] bytes = Utf8.GetBytes(json);
            if (bytes.Length > MaxFrameBytes) throw new InvalidDataException("Exec request exceeds frame size limit.");
            return bytes;
        }

        public static ExecRequest DecodeRequest(byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0 || bytes.Length > MaxFrameBytes)
                throw new InvalidDataException("Invalid exec request size.");
            string json;
            try { json = Utf8.GetString(bytes); }
            catch (DecoderFallbackException ex) { throw new InvalidDataException("Invalid UTF-8 in exec request.", ex); }

            IDictionary<string, object> data;
            try { data = Serializer().DeserializeObject(json) as IDictionary<string, object>; }
            catch (ArgumentException ex) { throw new InvalidDataException("Malformed exec request.", ex); }
            catch (InvalidOperationException ex) { throw new InvalidDataException("Malformed exec request.", ex); }
            if (data == null) throw new InvalidDataException("Exec request must be a JSON object.");

            int version = ReadInt(data, "Version");
            if (version != 1) throw new InvalidDataException("Unsupported exec protocol version.");

            string executable = ReadString(data, "Executable", 32768);
            string workingDirectory = ReadString(data, "WorkingDirectory", 32768);
            string[] arguments = ReadStringArray(data, "Arguments");
            Dictionary<string, string> env = ReadStringMap(data, "Environment");
            bool detach = ReadBool(data, "Detach");
            bool showWindow = ReadBool(data, "ShowWindow");
            bool forwardStdin = ReadBool(data, "ForwardStdin");
            int timeoutMs = ReadInt(data, "TimeoutMs");

            try {
                return new ExecRequest(executable, arguments, workingDirectory, env, detach, showWindow, forwardStdin, timeoutMs);
            }
            catch (ArgumentException ex) {
                throw new InvalidDataException(ex.Message, ex);
            }
        }

        public static byte[] EncodeInt32(int value)
        {
            return new[] {
                (byte)(value & 0xFF),
                (byte)((value >> 8) & 0xFF),
                (byte)((value >> 16) & 0xFF),
                (byte)((value >> 24) & 0xFF),
            };
        }

        public static int DecodeInt32(byte[] bytes)
        {
            if (bytes == null || bytes.Length != 4) throw new InvalidDataException("Expected 4-byte integer payload.");
            return bytes[0] | (bytes[1] << 8) | (bytes[2] << 16) | (bytes[3] << 24);
        }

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
            packet[1] = (byte)(count & 0xFF);
            packet[2] = (byte)((count >> 8) & 0xFF);
            packet[3] = (byte)((count >> 16) & 0xFF);
            packet[4] = (byte)((count >> 24) & 0xFF);
            if (count > 0) Buffer.BlockCopy(payload, offset, packet, HeaderBytes, count);

            await gate.WaitAsync(cancellationToken);
            try {
                await stream.WriteAsync(packet, 0, packet.Length, cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }
            finally {
                gate.Release();
            }
        }

        public static Task WriteFrameAsync(Stream stream, SemaphoreSlim gate, ExecFrameKind kind, byte[] payload, CancellationToken cancellationToken)
        {
            byte[] data = payload ?? Array.Empty<byte>();
            return WriteFrameAsync(stream, gate, kind, data, 0, data.Length, cancellationToken);
        }

        public static async Task<ExecFrame> ReadFrameAsync(Stream stream, CancellationToken cancellationToken)
        {
            byte[] header = new byte[HeaderBytes];
            int first = await stream.ReadAsync(header, 0, HeaderBytes, cancellationToken);
            if (first == 0) return null;
            int offset = first;
            while (offset < HeaderBytes) {
                int read = await stream.ReadAsync(header, offset, HeaderBytes - offset, cancellationToken);
                if (read == 0) throw new EndOfStreamException("Truncated exec frame header.");
                offset += read;
            }

            ExecFrameKind kind = (ExecFrameKind)header[0];
            if (!Enum.IsDefined(typeof(ExecFrameKind), kind))
                throw new InvalidDataException("Unknown exec frame type.");
            int length = header[1] | (header[2] << 8) | (header[3] << 16) | (header[4] << 24);
            if (length < 0 || length > MaxFrameBytes)
                throw new InvalidDataException("Invalid exec frame length.");

            byte[] payload = length == 0 ? Array.Empty<byte>() : new byte[length];
            int bodyOffset = 0;
            while (bodyOffset < length) {
                int read = await stream.ReadAsync(payload, bodyOffset, length - bodyOffset, cancellationToken);
                if (read == 0) throw new EndOfStreamException("Truncated exec frame payload.");
                bodyOffset += read;
            }
            return new ExecFrame(kind, payload);
        }

        static int ReadInt(IDictionary<string, object> data, string key)
        {
            object value;
            if (!data.TryGetValue(key, out value) || !(value is int))
                throw new InvalidDataException("Invalid exec integer field: " + key);
            return (int)value;
        }

        static bool ReadBool(IDictionary<string, object> data, string key)
        {
            object value;
            if (!data.TryGetValue(key, out value)) return false;
            if (!(value is bool)) throw new InvalidDataException("Invalid exec boolean field: " + key);
            return (bool)value;
        }

        static string ReadString(IDictionary<string, object> data, string key, int maxLength)
        {
            object value;
            if (!data.TryGetValue(key, out value) || value == null) return "";
            string text = value as string;
            if (text == null || text.Length > maxLength || text.IndexOf('\0') >= 0)
                throw new InvalidDataException("Invalid exec string field: " + key);
            return text;
        }

        static string[] ReadStringArray(IDictionary<string, object> data, string key)
        {
            object value;
            if (!data.TryGetValue(key, out value) || value == null) return Array.Empty<string>();
            object[] items = value as object[];
            if (items == null) throw new InvalidDataException("Invalid exec array field: " + key);
            string[] result = new string[items.Length];
            for (int i = 0; i < items.Length; i++) {
                string text = items[i] as string;
                if (text == null || text.IndexOf('\0') >= 0)
                    throw new InvalidDataException("Invalid exec argument item.");
                result[i] = text;
            }
            return result;
        }

        static Dictionary<string, string> ReadStringMap(IDictionary<string, object> data, string key)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            object value;
            if (!data.TryGetValue(key, out value) || value == null) return result;
            var map = value as IDictionary<string, object>;
            if (map == null) throw new InvalidDataException("Invalid exec map field: " + key);
            foreach (KeyValuePair<string, object> pair in map) {
                string text = pair.Value as string;
                if (text == null || text.IndexOf('\0') >= 0)
                    throw new InvalidDataException("Invalid exec environment value for " + pair.Key);
                result[pair.Key] = text;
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
            bool hasSeparator = executable.IndexOf('\\') >= 0 || executable.IndexOf('/') >= 0;
            if (hasSeparator) {
                string baseCandidate = Path.IsPathRooted(executable) || string.IsNullOrEmpty(workingDirectory)
                    ? Path.GetFullPath(executable)
                    : Path.GetFullPath(Path.Combine(workingDirectory, executable));
                string found = ProbeFile(baseCandidate, extensions);
                return found ?? baseCandidate;
            }

            string pathVar = EffectiveEnv("PATH", envOverrides, readEnv);
            if (!string.IsNullOrEmpty(pathVar)) {
                foreach (string rawEntry in pathVar.Split(';')) {
                    string dir = rawEntry.Trim().Trim('"');
                    if (dir.Length == 0) continue;
                    string candidate;
                    try { candidate = Path.Combine(dir, executable); }
                    catch (ArgumentException) { continue; }
                    string found = ProbeFile(candidate, extensions);
                    if (found != null) return found;
                }
            }
            return executable;
        }

        public static ProcessStartInfo BuildStartInfo(ExecRequest request, Func<string, string> readEnv)
        {
            if (!string.IsNullOrEmpty(request.WorkingDirectory) && !Directory.Exists(request.WorkingDirectory))
                throw new DirectoryNotFoundException("Working directory does not exist: " + request.WorkingDirectory);

            string resolved = ResolveExecutable(request.Executable, request.WorkingDirectory, request.Environment, readEnv);
            string joinedArgs = NativeArguments.Join(request.Arguments);
            string fileName = resolved;
            string arguments = joinedArgs;

            if (IsBatchScript(resolved)) {
                fileName = Path.Combine(Environment.SystemDirectory, "cmd.exe");
                string batchLine = NativeArguments.Quote(resolved) + (joinedArgs.Length > 0 ? " " + joinedArgs : "");
                arguments = "/d /s /c \"" + batchLine + "\"";
            }

            var start = new ProcessStartInfo(fileName, arguments) {
                UseShellExecute = false,
                CreateNoWindow = !request.ShowWindow,
                WindowStyle = request.ShowWindow ? ProcessWindowStyle.Normal : ProcessWindowStyle.Hidden,
                RedirectStandardInput = !request.Detach,
                RedirectStandardOutput = !request.Detach,
                RedirectStandardError = !request.Detach,
            };
            if (!string.IsNullOrEmpty(request.WorkingDirectory))
                start.WorkingDirectory = request.WorkingDirectory;
            foreach (KeyValuePair<string, string> pair in request.Environment)
                start.EnvironmentVariables[pair.Key] = pair.Value;
            return start;
        }

        static bool IsBatchScript(string path)
        {
            string ext = Path.GetExtension(path);
            return string.Equals(ext, ".cmd", StringComparison.OrdinalIgnoreCase)
                || string.Equals(ext, ".bat", StringComparison.OrdinalIgnoreCase);
        }

        static string ProbeFile(string basePath, string[] extensions)
        {
            try {
                if (Path.HasExtension(basePath) && File.Exists(basePath)) return basePath;
                for (int i = 0; i < extensions.Length; i++) {
                    string withExt = basePath + extensions[i];
                    if (File.Exists(withExt)) return withExt;
                }
                if (File.Exists(basePath)) return basePath;
            }
            catch (ArgumentException) { }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return null;
        }

        static string EffectiveEnv(string name, IDictionary<string, string> overrides, Func<string, string> readEnv)
        {
            if (overrides != null) {
                string value;
                if (overrides.TryGetValue(name, out value)) return value;
            }
            return readEnv != null ? readEnv(name) : null;
        }

        static string[] ParsePathExt(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return DefaultPathExt;
            var list = new List<string>();
            foreach (string part in raw.Split(';')) {
                string trimmed = part.Trim();
                if (trimmed.Length > 0 && trimmed[0] == '.') list.Add(trimmed);
            }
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

        ExecServer(
            string pipeName,
            PipeSecurity security,
            Func<NamedPipeServerStream, bool> authorize,
            Func<bool> isActiveSession,
            Action<string> log)
        {
            this.pipeName = pipeName;
            this.security = security;
            this.authorize = authorize;
            this.isActiveSession = isActiveSession;
            this.log = log;
            acceptThread = new Thread(AcceptLoop) { IsBackground = true, Name = "AnnexExecAccept" };
            acceptThread.Start();
        }

        public static ExecServer Start(
            string pipeName,
            PipeSecurity security,
            string expectedExecutablePath,
            int serverSession,
            Func<bool> isChild,
            Action<string> log)
        {
            return new ExecServer(
                pipeName,
                security,
                pipe => {
                    uint pid;
                    if (!Win32.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out pid))
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                    ProcessInfo peer = NativeProcess.Peer(pid);
                    return PeerIdentity.IsCaller(peer.ExecutablePath, peer.SessionId, expectedExecutablePath, serverSession);
                },
                isChild,
                log);
        }

        internal static ExecServer StartForTesting(string pipeName, Func<NamedPipeServerStream, bool> authorize, Func<bool> isActiveSession, Action<string> log)
        {
            return new ExecServer(pipeName, null, authorize, isActiveSession, log);
        }

        void AcceptLoop()
        {
            while (!stop.IsCancellationRequested) {
                NamedPipeServerStream pipe = null;
                try {
                    pipe = security != null
                        ? new NamedPipeServerStream(pipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 65536, 65536, security)
                        : new NamedPipeServerStream(pipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 65536, 65536);

                    Task wait = pipe.WaitForConnectionAsync(stop.Token);
                    wait.GetAwaiter().GetResult();

                    NamedPipeServerStream connected = pipe;
                    pipe = null;
                    _ = Task.Run(() => HandleConnectionAsync(connected));
                }
                catch (OperationCanceledException) {
                    if (pipe != null) pipe.Dispose();
                    break;
                }
                catch (Exception ex) {
                    if (pipe != null) pipe.Dispose();
                    if (stop.IsCancellationRequested) break;
                    SafeLog("exec accept failed: " + ex.Message);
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

                    ExecRequest request = ExecWire.DecodeRequest(first.Payload);
                    await RunRequestAsync(pipe, writeGate, request);
                }
                catch (Exception ex) {
                    SafeLog("exec connection failed: " + ex.Message);
                    await TrySendErrorAndExitAsync(pipe, writeGate, ex.Message, 1);
                }
            }
        }

        async Task RunRequestAsync(NamedPipeServerStream pipe, SemaphoreSlim writeGate, ExecRequest request)
        {
            ProcessStartInfo start;
            try {
                start = ExecProcess.BuildStartInfo(request, Environment.GetEnvironmentVariable);
            }
            catch (Exception ex) {
                await TrySendErrorAndExitAsync(pipe, writeGate, ex.Message, 1);
                return;
            }

            if (request.Detach) {
                try {
                    using (Process detached = Process.Start(start)) {
                        if (detached == null) {
                            await TrySendErrorAndExitAsync(pipe, writeGate, "Windows did not return a process handle.", 1);
                            return;
                        }
                        await ExecWire.WriteFrameAsync(pipe, writeGate, ExecFrameKind.Started, ExecWire.EncodeInt32(detached.Id), stop.Token);
                        await ExecWire.WriteFrameAsync(pipe, writeGate, ExecFrameKind.Exit, ExecWire.EncodeInt32(0), stop.Token);
                    }
                }
                catch (Exception ex) {
                    await TrySendErrorAndExitAsync(pipe, writeGate, ex.Message, 1);
                }
                return;
            }

            using (Win32.SafeJobHandle job = Win32.CreateKillOnCloseJob())
            using (var process = new Process { StartInfo = start, EnableRaisingEvents = true })
            using (var runCts = CancellationTokenSource.CreateLinkedTokenSource(stop.Token)) {
                var exitTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                var abortTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                int timedOut = 0;
                int canceled = 0;
                int disconnected = 0;

                process.Exited += delegate {
                    try { exitTcs.TrySetResult(process.ExitCode); }
                    catch (Exception) { exitTcs.TrySetResult(1); }
                };

                try {
                    if (!process.Start()) {
                        await TrySendErrorAndExitAsync(pipe, writeGate, "Windows did not return a process handle.", 1);
                        return;
                    }
                }
                catch (Exception ex) {
                    await TrySendErrorAndExitAsync(pipe, writeGate, ex.Message, 1);
                    return;
                }

                if (job != null) {
                    try { Win32.AssignProcessToJobObject(job, process.Handle); }
                    catch (InvalidOperationException) { }
                }

                if (process.HasExited) {
                    try { exitTcs.TrySetResult(process.ExitCode); }
                    catch (Exception) { exitTcs.TrySetResult(1); }
                }

                await ExecWire.WriteFrameAsync(pipe, writeGate, ExecFrameKind.Started, ExecWire.EncodeInt32(process.Id), runCts.Token);

                if (!request.ForwardStdin) {
                    try { process.StandardInput.Close(); }
                    catch (IOException) { }
                    catch (ObjectDisposedException) { }
                }

                Action killTree = delegate {
                    if (job != null && !job.IsClosed && !job.IsInvalid) {
                        try { Win32.TerminateJobObject(job, 130); }
                        catch (Exception) { }
                    }
                    try { if (!process.HasExited) process.Kill(); }
                    catch (Exception) { }
                };

                Timer timeoutTimer = null;
                if (request.TimeoutMs > 0) {
                    timeoutTimer = new Timer(delegate {
                        if (exitTcs.Task.IsCompleted) return;
                        if (Interlocked.Exchange(ref timedOut, 1) == 0) {
                            killTree();
                            abortTcs.TrySetResult(true);
                        }
                    }, null, request.TimeoutMs, Timeout.Infinite);
                }

                Task stdoutPump = PumpOutputAsync(process.StandardOutput.BaseStream, pipe, writeGate, ExecFrameKind.Stdout, runCts.Token);
                Task stderrPump = PumpOutputAsync(process.StandardError.BaseStream, pipe, writeGate, ExecFrameKind.Stderr, runCts.Token);
                Task controlPump = PumpControlAsync(pipe, process, request.ForwardStdin, () => {
                    Interlocked.Exchange(ref canceled, 1);
                    killTree();
                    abortTcs.TrySetResult(true);
                }, () => {
                    Interlocked.Exchange(ref disconnected, 1);
                    killTree();
                    abortTcs.TrySetResult(true);
                }, runCts.Token);

                try {
                    await Task.WhenAny(exitTcs.Task, abortTcs.Task);
                    if (Volatile.Read(ref disconnected) != 0) {
                        runCts.Cancel();
                        return;
                    }

                    if (Volatile.Read(ref timedOut) != 0 || Volatile.Read(ref canceled) != 0)
                        await Task.WhenAny(exitTcs.Task, Task.Delay(2000));

                    // Wait for all buffered stdout/stderr bytes to drain before sending Exit.
                    await Task.WhenAny(Task.WhenAll(stdoutPump, stderrPump), Task.Delay(3000));

                    if (Volatile.Read(ref timedOut) != 0) {
                        await TrySendErrorAndExitAsync(pipe, writeGate, "Command timed out after " + request.TimeoutMs.ToString(CultureInfo.InvariantCulture) + " ms.", 124);
                    } else if (Volatile.Read(ref canceled) != 0) {
                        await ExecWire.WriteFrameAsync(pipe, writeGate, ExecFrameKind.Exit, ExecWire.EncodeInt32(130), CancellationToken.None);
                    } else {
                        int exitCode = exitTcs.Task.IsCompleted ? exitTcs.Task.Result : 1;
                        await ExecWire.WriteFrameAsync(pipe, writeGate, ExecFrameKind.Exit, ExecWire.EncodeInt32(exitCode), CancellationToken.None);
                    }

                    // Give the client a brief window to read Exit and close cleanly before server closes the pipe.
                    await Task.WhenAny(controlPump, Task.Delay(500));
                }
                finally {
                    if (timeoutTimer != null) timeoutTimer.Dispose();
                    runCts.Cancel();
                    killTree();
                    ObserveTask(stdoutPump);
                    ObserveTask(stderrPump);
                    ObserveTask(controlPump);
                }
            }
        }

        static async Task PumpOutputAsync(Stream source, Stream pipe, SemaphoreSlim writeGate, ExecFrameKind kind, CancellationToken cancellationToken)
        {
            byte[] buffer = new byte[ExecWire.ChunkBytes];
            try {
                for (;;) {
                    int read = await source.ReadAsync(buffer, 0, buffer.Length, cancellationToken);
                    if (read <= 0) break;
                    await ExecWire.WriteFrameAsync(pipe, writeGate, kind, buffer, 0, read, cancellationToken);
                }
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
            catch (OperationCanceledException) { }
        }

        static async Task PumpControlAsync(Stream pipe, Process process, bool forwardStdin, Action onCancel, Action onDisconnect, CancellationToken cancellationToken)
        {
            try {
                for (;;) {
                    ExecFrame frame = await ExecWire.ReadFrameAsync(pipe, cancellationToken);
                    if (frame == null) {
                        onDisconnect();
                        return;
                    }
                    if (frame.Kind == ExecFrameKind.Stdin) {
                        if (forwardStdin && frame.Payload.Length > 0) {
                            try {
                                await process.StandardInput.BaseStream.WriteAsync(frame.Payload, 0, frame.Payload.Length, cancellationToken);
                                await process.StandardInput.BaseStream.FlushAsync(cancellationToken);
                            }
                            catch (IOException) { }
                            catch (ObjectDisposedException) { }
                        }
                    } else if (frame.Kind == ExecFrameKind.StdinEof) {
                        try { process.StandardInput.Close(); }
                        catch (IOException) { }
                        catch (ObjectDisposedException) { }
                    } else if (frame.Kind == ExecFrameKind.Cancel) {
                        onCancel();
                        return;
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (IOException) { onDisconnect(); }
            catch (ObjectDisposedException) { }
        }

        static async Task TrySendErrorAndExitAsync(Stream pipe, SemaphoreSlim writeGate, string message, int exitCode)
        {
            try {
                await ExecWire.WriteFrameAsync(pipe, writeGate, ExecFrameKind.Error, ExecWire.EncodeText(message ?? "Command execution failed."), CancellationToken.None);
                await ExecWire.WriteFrameAsync(pipe, writeGate, ExecFrameKind.Exit, ExecWire.EncodeInt32(exitCode), CancellationToken.None);
            }
            catch (Exception) { }
        }

        static void ObserveTask(Task task)
        {
            if (task == null) return;
            _ = task.ContinueWith(t => GC.KeepAlive(t.Exception), CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }

        void SafeLog(string message)
        {
            if (log != null) log(message);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            stop.Cancel();
            try {
                // Poke our own pipe once to wake WaitForConnectionAsync cleanly if needed.
                using (var poke = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous))
                    poke.Connect(100);
            }
            catch (Exception) { }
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
            if (parsed.ShowHelp) {
                Console.Write(ExecArgs.UsageText);
                return 0;
            }
            if (parsed.Error != null) {
                Console.Error.WriteLine(parsed.Error);
                return 2;
            }

            uint childSession;
            bool found = Win32.WTSGetChildSessionId(out childSession);
            uint current = (uint)NativeProcess.CurrentSession();
            uint console = Win32.WTSGetActiveConsoleSessionId();
            if (!PeerIdentity.IsTarget(childSession, current, console) || !found) {
                Console.Error.WriteLine("No active Annex child desktop session was found. Start the Annex desktop first.");
                return 1;
            }

            string sid;
            using (var identity = WindowsIdentity.GetCurrent()) sid = identity.User.Value;
            string pipeName = PipeIdentity.ExecName(baseDirectory, sid, childSession);

            using (Stream stdout = Console.OpenStandardOutput())
            using (Stream stderr = Console.OpenStandardError()) {
                return RunOverPipe(
                    pipeName,
                    parsed.Request,
                    pipe => {
                        uint pid;
                        if (!Win32.GetNamedPipeServerProcessId(pipe.SafePipeHandle, out pid))
                            throw new Win32Exception(Marshal.GetLastWin32Error());
                        ProcessInfo peer = NativeProcess.Peer(pid);
                        if (!PeerIdentity.IsServer(peer.ExecutablePath, peer.SessionId, expectedExecutablePath, childSession))
                            throw new UnauthorizedAccessException("The Annex helper executable or session does not match.");
                    },
                    parsed.Request.ForwardStdin ? Console.OpenStandardInput() : null,
                    stdout,
                    stderr,
                    registerCancelKey: true);
            }
        }

        internal static int RunOverPipe(
            string pipeName,
            ExecRequest request,
            Action<NamedPipeClientStream> verifyServer,
            Stream stdin,
            Stream stdout,
            Stream stderr,
            bool registerCancelKey)
        {
            try {
                using (var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification))
                using (var writeGate = new SemaphoreSlim(1, 1))
                using (var done = new CancellationTokenSource()) {
                    try {
                        pipe.Connect(3000);
                    }
                    catch (TimeoutException) {
                        WriteErrorLine(stderr, "Could not connect to the Annex child helper exec pipe. If you updated Annex.exe, use End session then Start desktop to load the current helper.");
                        return 1;
                    }

                    if (verifyServer != null) verifyServer(pipe);

                    int canceled = 0;
                    ConsoleCancelEventHandler cancelHandler = delegate(object sender, ConsoleCancelEventArgs e) {
                        e.Cancel = true;
                        if (Interlocked.Exchange(ref canceled, 1) != 0) return;
                        try { ExecWire.WriteFrameAsync(pipe, writeGate, ExecFrameKind.Cancel, Array.Empty<byte>(), CancellationToken.None).Wait(500); }
                        catch (Exception) { }
                        done.Cancel();
                        try { pipe.Dispose(); }
                        catch (Exception) { }
                    };
                    if (registerCancelKey) Console.CancelKeyPress += cancelHandler;

                    try {
                        ExecWire.WriteFrameAsync(pipe, writeGate, ExecFrameKind.Request, ExecWire.EncodeRequest(request), done.Token).GetAwaiter().GetResult();

                        if (request.ForwardStdin && stdin != null) {
                            var stdinThread = new Thread(() => PumpStdin(stdin, pipe, writeGate, done.Token)) { IsBackground = true, Name = "AnnexExecStdin" };
                            stdinThread.Start();
                        }

                        for (;;) {
                            ExecFrame frame = ExecWire.ReadFrameAsync(pipe, done.Token).GetAwaiter().GetResult();
                            if (frame == null) {
                                if (Volatile.Read(ref canceled) != 0) return 130;
                                WriteErrorLine(stderr, "The Annex child helper disconnected before the command exited.");
                                return 1;
                            }
                            if (frame.Kind == ExecFrameKind.Stdout) {
                                if (frame.Payload.Length > 0) {
                                    stdout.Write(frame.Payload, 0, frame.Payload.Length);
                                    stdout.Flush();
                                }
                            } else if (frame.Kind == ExecFrameKind.Stderr) {
                                if (frame.Payload.Length > 0) {
                                    stderr.Write(frame.Payload, 0, frame.Payload.Length);
                                    stderr.Flush();
                                }
                            } else if (frame.Kind == ExecFrameKind.Error) {
                                WriteErrorLine(stderr, ExecWire.DecodeText(frame.Payload));
                            } else if (frame.Kind == ExecFrameKind.Exit) {
                                stdout.Flush();
                                stderr.Flush();
                                return ExecWire.DecodeInt32(frame.Payload);
                            }
                        }
                    }
                    catch (OperationCanceledException) {
                        return Volatile.Read(ref canceled) != 0 ? 130 : 1;
                    }
                    catch (ObjectDisposedException) {
                        return Volatile.Read(ref canceled) != 0 ? 130 : 1;
                    }
                    finally {
                        done.Cancel();
                        if (registerCancelKey) Console.CancelKeyPress -= cancelHandler;
                    }
                }
            }
            catch (Exception ex) {
                WriteErrorLine(stderr, ex.Message);
                return 1;
            }
        }

        static void PumpStdin(Stream stdin, Stream pipe, SemaphoreSlim writeGate, CancellationToken cancellationToken)
        {
            byte[] buffer = new byte[ExecWire.ChunkBytes];
            try {
                for (;;) {
                    int read = stdin.Read(buffer, 0, buffer.Length);
                    if (cancellationToken.IsCancellationRequested) return;
                    if (read <= 0) {
                        ExecWire.WriteFrameAsync(pipe, writeGate, ExecFrameKind.StdinEof, Array.Empty<byte>(), cancellationToken).GetAwaiter().GetResult();
                        return;
                    }
                    ExecWire.WriteFrameAsync(pipe, writeGate, ExecFrameKind.Stdin, buffer, 0, read, cancellationToken).GetAwaiter().GetResult();
                }
            }
            catch (Exception) { }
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
