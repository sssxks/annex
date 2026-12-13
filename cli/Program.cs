using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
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
            if (!File.Exists(launcher)) { Console.Error.WriteLine("Annex.exe was not found next to Annex.com in " + baseDir); return 1; }
            if (args == null || args.Length == 0) {
                try { using (Process p = Process.Start(new ProcessStartInfo(launcher) { UseShellExecute = false })) return p != null ? 0 : 1; }
                catch (Exception ex) { Console.Error.WriteLine("Could not launch Annex.exe: " + ex.Message); return 1; }
            }
            return ForwardCli(launcher, args);
        }

        static int ForwardCli(string launcher, string[] args)
        {
            bool forwardStdin = ShouldForwardStdin(args, Console.IsInputRedirected);
            var start = new ProcessStartInfo(launcher, string.Join(" ", args.Select(QuoteArgument))) {
                UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            if (!forwardStdin) start.EnvironmentVariables[NoStdinEnvVar] = "1";
            else start.EnvironmentVariables.Remove(NoStdinEnvVar);

            using (var process = new Process { StartInfo = start }) {
                try { if (!process.Start()) { Console.Error.WriteLine("Windows did not start Annex.exe."); return 1; } }
                catch (Exception ex) { Console.Error.WriteLine("Could not start Annex.exe: " + ex.Message); return 1; }

                int canceled = 0;
                ConsoleCancelEventHandler onCancel = (_, e) => {
                    e.Cancel = true;
                    if (Interlocked.Exchange(ref canceled, 1) == 0) try { if (!process.HasExited) process.Kill(); } catch { }
                };
                Console.CancelKeyPress += onCancel;
                try {
                    using (Stream stdout = Console.OpenStandardOutput())
                    using (Stream stderr = Console.OpenStandardError()) {
                        Thread outPump = StartPump(process.StandardOutput.BaseStream, stdout);
                        Thread errPump = StartPump(process.StandardError.BaseStream, stderr);
                        if (forwardStdin) StartPump(Console.OpenStandardInput(), process.StandardInput.BaseStream, () => { try { process.StandardInput.Close(); } catch { } });
                        else try { process.StandardInput.Close(); } catch { }

                        process.WaitForExit();
                        outPump.Join(); errPump.Join();
                        stdout.Flush(); stderr.Flush();
                    }
                } finally { Console.CancelKeyPress -= onCancel; }
                return Volatile.Read(ref canceled) != 0 ? 130 : process.ExitCode;
            }
        }

        static Thread StartPump(Stream source, Stream destination, Action onDone = null)
        {
            var t = new Thread(() => {
                byte[] buffer = new byte[BufferBytes];
                try {
                    int read;
                    while ((read = source.Read(buffer, 0, buffer.Length)) > 0) { destination.Write(buffer, 0, read); destination.Flush(); }
                } catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException) { }
                finally { onDone?.Invoke(); }
            }) { IsBackground = true };
            t.Start();
            return t;
        }

        static bool ShouldForwardStdin(string[] args, bool stdinRedirected)
        {
            if (args == null || args.Length == 0) return false;
            if (!string.Equals(args[0], "-exec", StringComparison.OrdinalIgnoreCase) && !string.Equals(args[0], "exec", StringComparison.OrdinalIgnoreCase))
                return stdinRedirected;
            bool forceStdin = false, noStdin = false;
            for (int i = 1; i < args.Length; i++) {
                string arg = args[i] ?? "";
                if (arg == "--" || arg.Length < 2 || arg[0] != '-') break;
                if (arg == "-d" || arg == "--detach") return false;
                if (arg == "-i" || arg == "--stdin") forceStdin = true;
                else if (arg == "--no-stdin") noStdin = true;
                else if (arg == "-C" || arg == "--cwd" || arg == "-e" || arg == "--env" || arg == "--timeout") i++;
            }
            return forceStdin || (!noStdin && stdinRedirected);
        }

        // CommandLineToArgvW/CRT quoting: backslashes preceding a quote or final delimiter must be doubled.
        static string QuoteArgument(string argument)
        {
            var result = new StringBuilder("\"");
            int slashes = 0;
            foreach (char c in argument ?? "") {
                if (c == '\\') { slashes++; continue; }
                result.Append('\\', c == '"' ? slashes * 2 + 1 : slashes).Append(c);
                slashes = 0;
            }
            return result.Append('\\', slashes * 2).Append('"').ToString();
        }
    }
}
