using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace DepAnalyzer.Api.Services.Updates;

public sealed class ProcessCommandExecutionRunner : ICommandExecutionRunner
{
    private static readonly TimeSpan MinTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan MaxTimeout = TimeSpan.FromSeconds(600);

    public async Task<CommandExecutionResult> RunAsync(
        CommandExecutionSpec spec,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(spec);

        // Defense-in-depth: validate executable and arguments against the allowlist before launching.
        PostUpdateCommandBuilder.ValidateAllowedCommand(spec.Executable, spec.Arguments);

        var clampedTimeout = spec.Timeout < MinTimeout
            ? MinTimeout
            : spec.Timeout > MaxTimeout
                ? MaxTimeout
                : spec.Timeout;

        var maxOutputBytes = Math.Max(1024, spec.MaxOutputBytes);
        var processFileName = ResolvePlatformExecutable(spec.Executable);

        var startInfo = new ProcessStartInfo(processFileName)
        {
            WorkingDirectory = spec.WorkingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        startInfo.Environment["CI"] = "true";
        startInfo.Environment["NO_COLOR"] = "1";
        startInfo.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        startInfo.Environment["DOTNET_NOLOGO"] = "1";
        startInfo.Environment["NPM_CONFIG_UPDATE_NOTIFIER"] = "false";
        startInfo.Environment["NPM_CONFIG_AUDIT"] = "false";
        startInfo.Environment["NPM_CONFIG_FUND"] = "false";

        if (spec.EnvironmentVariables is not null)
        {
            foreach (var (key, value) in spec.EnvironmentVariables)
            {
                startInfo.Environment[key] = value;
            }
        }

        foreach (var arg in spec.Arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        var stopwatch = Stopwatch.StartNew();
        Process? process;
        try
        {
            process = Process.Start(startInfo);
        }
        catch (Win32Exception ex)
        {
            stopwatch.Stop();
            return new CommandExecutionResult(
                ExitCode: null,
                Stdout: string.Empty,
                Stderr: string.Empty,
                TimedOut: false,
                OutputTruncated: false,
                DurationMs: stopwatch.ElapsedMilliseconds,
                StartupError: $"Failed to execute '{spec.Executable}': {ex.Message}");
        }

        if (process is null)
        {
            stopwatch.Stop();
            return new CommandExecutionResult(
                ExitCode: null,
                Stdout: string.Empty,
                Stderr: string.Empty,
                TimedOut: false,
                OutputTruncated: false,
                DurationMs: stopwatch.ElapsedMilliseconds,
                StartupError: $"Unable to start '{spec.Executable}' process.");
        }

        using (process)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(clampedTimeout);

            var stdoutTask = ReadBoundedAsync(process.StandardOutput, maxOutputBytes, CancellationToken.None);
            var stderrTask = ReadBoundedAsync(process.StandardError, maxOutputBytes, CancellationToken.None);

            var timedOut = false;
            try
            {
                await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                timedOut = true;
                TryKillProcessTree(process);
            }
            catch (OperationCanceledException)
            {
                TryKillProcessTree(process);
                throw;
            }

            var (stdout, stdoutTruncated) = await WaitForOutputSafeAsync(stdoutTask).ConfigureAwait(false);
            var (stderr, stderrTruncated) = await WaitForOutputSafeAsync(stderrTask).ConfigureAwait(false);
            stopwatch.Stop();

            return new CommandExecutionResult(
                ExitCode: timedOut ? null : process.ExitCode,
                Stdout: stdout,
                Stderr: stderr,
                TimedOut: timedOut,
                OutputTruncated: stdoutTruncated || stderrTruncated,
                DurationMs: stopwatch.ElapsedMilliseconds);
        }
    }

    private static string ResolvePlatformExecutable(string executable) =>
        string.Equals(executable, "npm", StringComparison.Ordinal) && OperatingSystem.IsWindows()
            ? "npm.cmd"
            : executable;

    private static void TryKillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Ignore errors if the process exited concurrently.
        }
    }

    private static async Task<(string Text, bool Truncated)> ReadBoundedAsync(
        StreamReader reader,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        var buffer = new char[4096];
        var builder = new StringBuilder();
        var capturedBytes = 0;
        var truncated = false;

        try
        {
            while (true)
            {
                var read = await reader.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)
                    .ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                if (!truncated)
                {
                    var chunkBytes = Encoding.UTF8.GetByteCount(buffer, 0, read);
                    if (capturedBytes + chunkBytes <= maxBytes)
                    {
                        builder.Append(buffer, 0, read);
                        capturedBytes += chunkBytes;
                    }
                    else
                    {
                        var remainingBytes = maxBytes - capturedBytes;
                        var charsToKeep = 0;
                        while (charsToKeep < read)
                        {
                            var nextByteCount = Encoding.UTF8.GetByteCount(buffer, charsToKeep, 1);
                            if (nextByteCount > remainingBytes)
                            {
                                break;
                            }

                            remainingBytes -= nextByteCount;
                            charsToKeep++;
                        }

                        if (charsToKeep > 0)
                        {
                            builder.Append(buffer, 0, charsToKeep);
                        }

                        truncated = true;
                    }
                }
            }
        }
        catch (IOException)
        {
            // Process pipe may close abruptly after Kill.
        }
        catch (ObjectDisposedException)
        {
            // Ignore disposal race during shutdown.
        }

        return (builder.ToString(), truncated);
    }

    private static async Task<(string Text, bool Truncated)> WaitForOutputSafeAsync(
        Task<(string Text, bool Truncated)> task)
    {
        try
        {
            var completed = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(5))).ConfigureAwait(false);
            if (completed == task)
            {
                return await task.ConfigureAwait(false);
            }
        }
        catch
        {
            // Best-effort draining after process termination.
        }

        return (string.Empty, false);
    }
}
