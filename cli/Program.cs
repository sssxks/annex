using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;

[assembly: AssemblyTitle("Annex CLI")]
[assembly: AssemblyProduct("Annex")]
[assembly: AssemblyDescription("Console shim for Annex.exe")]

namespace Annex.Cli
{
    static class Program
    {
        const int BufferBytes = 8192;
        const string NoStdinEnvVar = "ANNEX_NO_STDIN";

        static int Main(string[] args)
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string launcher = Path.Combine(baseDir, "Annex.exe");
            if (!File.Exists(launcher)) {
                Console.Error.WriteLine("Annex.exe was not found next to Annex.com in " + baseDir);
                return 1;
            }

            if (IsDetachedGuiCommand(args))
                return LaunchGuiDetached(launcher, args);

            return ForwardCli(launcher, args);
        }

        static bool IsDetachedGuiCommand(string[] args)
        {
            if (args == null || args.Length == 0) return true;
            return string.Equals(args[0], "-preview", StringComparison.OrdinalIgnoreCase);
        }

        static int LaunchGuiDetached(string launcher, string[] args)
        {
            try {
                var start = new ProcessStartInfo(launcher, JoinArguments(args)) {
                    UseShellExecute = false,
                };
                using (Process process = Process.Start(start))
                    return process != null ? 0 : 1;
            }
            catch (Exception ex) {
                Console.Error.WriteLine("Could not launch Annex.exe: " + ex.Message);
                return 1;
            }
        }

        static int ForwardCli(string launcher, string[] args)
        {
            bool forwardStdin = ShouldForwardStdin(args, Console.IsInputRedirected);
            var start = new ProcessStartInfo(launcher, JoinArguments(args)) {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            if (!forwardStdin)
                start.EnvironmentVariables[NoStdinEnvVar] = "1";
            else
                start.EnvironmentVariables.Remove(NoStdinEnvVar);

            using (var process = new Process { StartInfo = start }) {
                try {
                    if (!process.Start()) {
                        Console.Error.WriteLine("Windows did not start Annex.exe.");
                        return 1;
                    }
                }
                catch (Exception ex) {
                    Console.Error.WriteLine("Could not start Annex.exe: " + ex.Message);
                    return 1;
                }

                int canceled = 0;
                ConsoleCancelEventHandler onCancel = delegate(object sender, ConsoleCancelEventArgs e) {
                    e.Cancel = true;
                    if (Interlocked.Exchange(ref canceled, 1) != 0) return;
                    try { if (!process.HasExited) process.Kill(); }
                    catch (Exception) { }
                };
                Console.CancelKeyPress += onCancel;

                try {
                    using (Stream stdout = Console.OpenStandardOutput())
                    using (Stream stderr = Console.OpenStandardError()) {
                        var stdoutPump = new Thread(() => PumpStream(process.StandardOutput.BaseStream, stdout, flush: true)) {
                            IsBackground = true,
                            Name = "AnnexCliStdout",
                        };
                        var stderrPump = new Thread(() => PumpStream(process.StandardError.BaseStream, stderr, flush: true)) {
                            IsBackground = true,
                            Name = "AnnexCliStderr",
                        };
                        stdoutPump.Start();
                        stderrPump.Start();

                        if (forwardStdin) {
                            Stream stdin = Console.OpenStandardInput();
                            var stdinPump = new Thread(() => {
                                PumpStream(stdin, process.StandardInput.BaseStream, flush: true);
                                try { process.StandardInput.Close(); }
                                catch (Exception) { }
                            }) {
                                IsBackground = true,
                                Name = "AnnexCliStdin",
                            };
                            stdinPump.Start();
                        } else {
                            try { process.StandardInput.Close(); }
                            catch (Exception) { }
                        }

                        process.WaitForExit();
                        stdoutPump.Join();
                        stderrPump.Join();
                        stdout.Flush();
                        stderr.Flush();
                    }
                }
                finally {
                    Console.CancelKeyPress -= onCancel;
                }

                return Volatile.Read(ref canceled) != 0 ? 130 : process.ExitCode;
            }
        }

        static bool ShouldForwardStdin(string[] args, bool stdinRedirected)
        {
            if (args == null || args.Length == 0) return false;
            bool isExec = string.Equals(args[0], "-exec", StringComparison.OrdinalIgnoreCase)
                || string.Equals(args[0], "exec", StringComparison.OrdinalIgnoreCase);
            if (!isExec) return stdinRedirected;

            bool forceStdin = false;
            bool noStdin = false;
            int index = 1;
            while (index < args.Length) {
                string arg = args[index] ?? "";
                if (arg == "--" || arg.Length < 2 || arg[0] != '-') break;
                if (arg == "-d" || arg == "--detach")
                    return false;
                if (arg == "-i" || arg == "--stdin") {
                    forceStdin = true;
                    index++;
                } else if (arg == "--no-stdin") {
                    noStdin = true;
                    index++;
                } else if (arg == "-C" || arg == "--cwd" || arg == "-e" || arg == "--env" || arg == "--timeout") {
                    index += 2;
                } else {
                    index++;
                }
            }
            return forceStdin || (!noStdin && stdinRedirected);
        }

        static void PumpStream(Stream source, Stream destination, bool flush)
        {
            byte[] buffer = new byte[BufferBytes];
            try {
                for (;;) {
                    int read = source.Read(buffer, 0, buffer.Length);
                    if (read <= 0) break;
                    destination.Write(buffer, 0, read);
                    if (flush) destination.Flush();
                }
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
        }

        // CommandLineToArgvW/CRT quoting: backslashes preceding a quote or final delimiter must be doubled.
        static string QuoteArgument(string argument)
        {
            string text = argument ?? "";
            var result = new StringBuilder("\"");
            int slashes = 0;
            foreach (char character in text) {
                if (character == '\\') {
                    slashes++;
                    continue;
                }
                if (character == '"')
                    result.Append('\\', slashes * 2 + 1);
                else
                    result.Append('\\', slashes);
                result.Append(character);
                slashes = 0;
            }
            return result.Append('\\', slashes * 2).Append('"').ToString();
        }

        static string JoinArguments(string[] arguments)
        {
            if (arguments == null || arguments.Length == 0) return "";
            string[] quoted = new string[arguments.Length];
            for (int i = 0; i < arguments.Length; i++)
                quoted[i] = QuoteArgument(arguments[i]);
            return string.Join(" ", quoted);
        }
    }
}
