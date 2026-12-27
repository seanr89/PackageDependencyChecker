namespace DepAnalyzer.Api.Services.Git;

public sealed record GitCommandResult(int ExitCode, string Stdout, string Stderr);

public interface IGitCommandRunner
{
    Task<GitCommandResult> RunAsync(
        string workingDirectory,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken = default);
}
