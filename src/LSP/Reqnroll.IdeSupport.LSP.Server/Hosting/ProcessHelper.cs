#nullable disable

using Reqnroll.IdeSupport.Common.Configuration.Model;
using Reqnroll.IdeSupport.Common.Logging;
using System.Text.RegularExpressions;

namespace Reqnroll.IdeSupport.LSP.Server.Hosting;

/// <summary>Runs external command-line processes and captures their exit code, output, and errors.</summary>
public static class ProcessHelper
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(2);

    /// <summary>Starts the given executable with the supplied arguments and waits for it to exit, capturing its output.</summary>
    /// <param name="throwException">When true, exceptions from starting or running the process are rethrown instead of being captured in the result.</param>
    /// <param name="logger">
    /// Optional sink for best-effort failures that don't affect the returned result (e.g. a failed
    /// attempt to kill an already-timed-out process) — falls back to <see cref="Debug.WriteLine(object)"/>
    /// when omitted, which is invisible outside a debugger and left no trace at all before.
    /// </param>
    /// <returns>The captured exit code, standard output, and standard error, or a failure result if <paramref name="throwException"/> is false and an error occurred.</returns>
    public static RunProcessResult RunProcess(string workingDirectory, string executablePath,
        IEnumerable<string> arguments, TimeSpan? timeout = null, bool throwException = false, Encoding encoding = null,
        IIdeSupportLogger logger = null)
    {
        var parameters = string.Join(" ", arguments.Select(GetSafeArgument));
        try
        {
            return RunProcessInternal(workingDirectory, executablePath, parameters, timeout, encoding, logger);
        }
        catch (Exception ex)
        {
            if (throwException)
                throw;

            return new RunProcessResult(-1, "", ex.Message, executablePath, parameters, workingDirectory);
        }
    }

    private static RunProcessResult RunProcessInternal(string workingDirectory, string executablePath,
        string parameters, TimeSpan? timeout, Encoding encoding, IIdeSupportLogger logger)
    {
        timeout = timeout ?? DefaultTimeout;

        if (workingDirectory == null || !Directory.Exists(workingDirectory))
            throw new IdeSupportConfigurationException($"Unable to find directory: {workingDirectory}");

        // A bare command name (no directory component, e.g. "dotnet") is meant to be resolved by
        // the OS via PATH when the process launches — File.Exists can't check that, so only
        // pre-validate paths that look like real file paths. If a bare command genuinely isn't
        // resolvable, Process.Start below throws and that failure is surfaced normally.
        var looksLikeFilePath = executablePath != null && !string.IsNullOrEmpty(Path.GetDirectoryName(executablePath));
        if (executablePath == null || (looksLikeFilePath && !File.Exists(executablePath)))
            throw new IdeSupportConfigurationException($"Unable to find process: {executablePath}");

        ProcessStartInfo psi = new ProcessStartInfo(executablePath, parameters)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = workingDirectory
        };

        if (encoding != null)
        {
            psi.StandardOutputEncoding = encoding;
            psi.StandardErrorEncoding = encoding;
        }

        using var process = new Process
        {
            StartInfo = psi,
            EnableRaisingEvents = true
        };

        var consoleOutBuilder = new StringBuilder();
        var consoleErrorBuilder = new StringBuilder();

        using (var outputCollector = new ProcessOutputCollector(process, consoleOutBuilder, consoleErrorBuilder, logger))
        {
            if (!process.Start())
                throw new InvalidOperationException("Could not start process");

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            var timeOutInMilliseconds = Convert.ToInt32(timeout.Value.TotalMilliseconds);
            if (!process.WaitForExit(timeOutInMilliseconds) ||
                !outputCollector.OutputWaitHandle.WaitOne(timeOutInMilliseconds) ||
                !outputCollector.ErrorWaitHandle.WaitOne(timeOutInMilliseconds))
                throw new TimeoutException(
                    $"Process {psi.FileName} {psi.Arguments} took longer than {timeout.Value.TotalMinutes} min to complete");
        }

        return new RunProcessResult(process.ExitCode, consoleOutBuilder.ToString(), consoleErrorBuilder.ToString(),
            psi.FileName, psi.Arguments, psi.WorkingDirectory, process.Id);
    }

    private static string GetSafeArgument(string arg)
    {
        if (string.IsNullOrEmpty(arg))
            return "\"\"";

        if (!arg.Contains(' ') || arg.StartsWith("\""))
            return arg;

        //source: https://stackoverflow.com/a/12364234/26530
        string value = Regex.Replace(arg, @"(\\*)" + "\"", @"$1\$0");
        value = Regex.Replace(value, @"^(.*\s.*?)(\\*)$", "\"$1$2$2\"", RegexOptions.Singleline);
        return value;
    }

    /// <summary>The captured outcome of running an external process via <see cref="ProcessHelper.RunProcess"/>.</summary>
    public class RunProcessResult
    {
        /// <summary>Creates a result describing how a process invocation completed.</summary>
        public RunProcessResult(int exitCode, string standardOut, string standardError, string executablePath,
            string arguments, string workingDirectory, int? processId = null)
        {
            ExitCode = exitCode;
            StandardOut = standardOut ?? "";
            StandardError = standardError;
            ExecutablePath = executablePath;
            Arguments = arguments;
            WorkingDirectory = workingDirectory;
            ProcessId = processId;
        }

        /// <summary>The process's exit code.</summary>
        public int ExitCode { get; }
        /// <summary>
        /// The OS process ID the executable ran under, or <see langword="null"/> if the process
        /// never started — e.g. lets a caller point a reader at the matching
        /// <c>reqnroll-*-connector-*-{pid}.log</c> file for a Connector invocation.
        /// </summary>
        public int? ProcessId { get; }
        /// <summary>Everything the process wrote to standard output.</summary>
        public string StandardOut { get; }
        /// <summary>Everything the process wrote to standard error.</summary>
        public string StandardError { get; }
        /// <summary>Path of the executable that was run.</summary>
        public string ExecutablePath { get; }
        /// <summary>Command-line arguments passed to the executable.</summary>
        public string Arguments { get; }
        /// <summary>Working directory the process was launched from.</summary>
        public string WorkingDirectory { get; }

        /// <summary>True if the process wrote anything to standard error.</summary>
        public bool HasErrors => !string.IsNullOrWhiteSpace(StandardError);

        /// <summary>The working directory, executable, and arguments formatted as a single command-line string.</summary>
        public string CommandLine =>
            $"{WorkingDirectory}> {ExecutablePath} {Arguments}";
    }

    /// <summary>
    /// Collects a process's redirected output and signals when each stream reaches its end.
    /// </summary>
    /// <remarks>
    /// The async stream readers raise their callbacks on thread-pool threads, and unsubscribing
    /// in <see cref="Dispose"/> does not wait for a callback that has already started. Every
    /// callback therefore takes <see cref="_sync"/> and returns once <see cref="_disposed"/> is
    /// set, so a late end-of-stream callback can't call <see cref="EventWaitHandle.Set"/> on a
    /// disposed handle — that throws on a thread-pool thread and ends the whole process.
    /// </remarks>
    internal sealed class ProcessOutputCollector : IDisposable
    {
        private readonly Process _process;
        private readonly IIdeSupportLogger _logger;
        private readonly object _sync = new();
        private bool _disposed;

        public ProcessOutputCollector(Process process, StringBuilder consoleOutBuilder,
            StringBuilder consoleErrorBuilder, IIdeSupportLogger logger)
        {
            _process = process;
            _logger = logger;
            ConsoleOutBuilder = consoleOutBuilder;
            ConsoleErrorBuilder = consoleErrorBuilder;
            OutputWaitHandle = new AutoResetEvent(false);
            ErrorWaitHandle = new AutoResetEvent(false);

            process.OutputDataReceived += ProcessOnOutputDataReceived;
            process.ErrorDataReceived += ProcessOnErrorDataReceived;
        }

        public AutoResetEvent OutputWaitHandle { get; }
        public AutoResetEvent ErrorWaitHandle { get; }
        public StringBuilder ConsoleOutBuilder { get; }
        public StringBuilder ConsoleErrorBuilder { get; }

        public void Dispose()
        {
            _process.OutputDataReceived -= ProcessOnOutputDataReceived;
            _process.ErrorDataReceived -= ProcessOnErrorDataReceived;

            lock (_sync)
            {
                if (_disposed)
                    return;
                _disposed = true;

                OutputWaitHandle.Dispose();
                ErrorWaitHandle.Dispose();
            }

            KillProcessIfRunning();
        }

        /// <summary>Handles one line of standard output; <see langword="null"/> marks the end of the stream.</summary>
        internal void OnOutputData(string data) => OnData(data, ConsoleOutBuilder, OutputWaitHandle);

        /// <summary>Handles one line of standard error; <see langword="null"/> marks the end of the stream.</summary>
        internal void OnErrorData(string data) => OnData(data, ConsoleErrorBuilder, ErrorWaitHandle);

        private void ProcessOnOutputDataReceived(object sender, DataReceivedEventArgs e) => OnOutputData(e.Data);

        private void ProcessOnErrorDataReceived(object sender, DataReceivedEventArgs e) => OnErrorData(e.Data);

        private void OnData(string data, StringBuilder builder, EventWaitHandle endOfStream)
        {
            lock (_sync)
            {
                // After Dispose the caller has either seen both streams end or given up waiting
                // (a timeout), and the wait handles are gone: drop late lines and signals.
                if (_disposed)
                    return;

                if (data == null)
                    endOfStream.Set();
                else
                    builder.AppendLine(data);
            }
        }

        private void KillProcessIfRunning()
        {
            bool hasExited;
            try
            {
                hasExited = _process.HasExited;
            }
            catch (InvalidOperationException)
            {
                // The process never started (Start threw). There is nothing to kill, and throwing
                // here would replace the original exception as the using block unwinds.
                return;
            }

            if (hasExited)
                return;

            try
            {
                _process.Kill();
            }
            catch (Exception ex)
            {
                if (_logger != null)
                    _logger.LogWarning($"Failed to kill timed-out process: {ex.Message}");
                else
                    Debug.WriteLine(ex);
            }
        }
    }
}
