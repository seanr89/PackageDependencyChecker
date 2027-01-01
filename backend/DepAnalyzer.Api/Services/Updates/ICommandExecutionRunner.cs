namespace DepAnalyzer.Api.Services.Updates;

public sealed record CommandExecutionSpec(
    string Executable,
    IReadOnlyList<string> Arguments,
    string WorkingDirectory,
    TimeSpan Timeout,
    int MaxOutputBytes,
    IReadOnlyDictionary<string, string>? EnvironmentVariables = null);

public sealed record CommandExecutionResult(
    int? ExitCode,
    string Stdout,
    string Stderr,
    bool TimedOut,
    bool OutputTruncated,
    long DurationMs,
    string? StartupError = null);

public interface ICommandExecutionRunner
{
    Task<CommandExecutionResult> RunAsync(
        CommandExecutionSpec spec,
        CancellationToken cancellationToken = default);
}
