using DepAnalyzer.Api.Models;
using DepAnalyzer.Api.Services.RepoScanner;

namespace DepAnalyzer.Api.Services.Updates;

public static class PostUpdateCommandBuilder
{
    private static readonly HashSet<string> AllowedDotNetVerbs = new(StringComparer.Ordinal)
    {
        "restore",
        "build",
        "test"
    };

    private static readonly string[][] AllowedNpmArgumentLists =
    [
        ["install", "--package-lock-only"],
        ["install"],
        ["run", "build"],
        ["test"]
    ];

    public static CommandExecutionSpec BuildNpmLockfileSync(
        string canonicalRepoRoot,
        string workingDirectory,
        NpmSyncMode syncMode,
        TimeSpan timeout,
        int maxOutputBytes)
    {
        var args = syncMode == NpmSyncMode.FullInstall
            ? new[] { "install" }
            : new[] { "install", "--package-lock-only" };

        return CreateValidatedSpec(canonicalRepoRoot, "npm", args, workingDirectory, timeout, maxOutputBytes);
    }

    public static CommandExecutionSpec BuildNpmBuild(
        string canonicalRepoRoot,
        string workingDirectory,
        TimeSpan timeout,
        int maxOutputBytes) =>
        CreateValidatedSpec(canonicalRepoRoot, "npm", ["run", "build"], workingDirectory, timeout, maxOutputBytes);

    public static CommandExecutionSpec BuildNpmTest(
        string canonicalRepoRoot,
        string workingDirectory,
        TimeSpan timeout,
        int maxOutputBytes) =>
        CreateValidatedSpec(canonicalRepoRoot, "npm", ["test"], workingDirectory, timeout, maxOutputBytes);

    public static CommandExecutionSpec BuildDotNetRestore(
        string canonicalRepoRoot,
        string workingDirectory,
        string csprojFileName,
        TimeSpan timeout,
        int maxOutputBytes) =>
        CreateValidatedSpec(canonicalRepoRoot, "dotnet", ["restore", csprojFileName], workingDirectory, timeout, maxOutputBytes);

    public static CommandExecutionSpec BuildDotNetBuild(
        string canonicalRepoRoot,
        string workingDirectory,
        string csprojFileName,
        TimeSpan timeout,
        int maxOutputBytes) =>
        CreateValidatedSpec(canonicalRepoRoot, "dotnet", ["build", csprojFileName], workingDirectory, timeout, maxOutputBytes);

    public static CommandExecutionSpec BuildDotNetTest(
        string canonicalRepoRoot,
        string workingDirectory,
        string csprojFileName,
        TimeSpan timeout,
        int maxOutputBytes) =>
        CreateValidatedSpec(canonicalRepoRoot, "dotnet", ["test", csprojFileName], workingDirectory, timeout, maxOutputBytes);

    public static CommandExecutionSpec CreateValidatedSpec(
        string canonicalRepoRoot,
        string executable,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        TimeSpan timeout,
        int maxOutputBytes)
    {
        ValidateAllowedCommand(executable, arguments);

        var validatedRoot = RepoPathGuard.ValidateAndCanonicalizeDirectory(canonicalRepoRoot);
        var validatedWorkDir = ValidateWorkingDirectory(validatedRoot, workingDirectory);

        return new CommandExecutionSpec(
            Executable: executable,
            Arguments: arguments.ToArray(),
            WorkingDirectory: validatedWorkDir,
            Timeout: timeout,
            MaxOutputBytes: maxOutputBytes);
    }

    public static string ValidateWorkingDirectory(string canonicalRepoRoot, string workingDirectory)
    {
        var validatedRoot = RepoPathGuard.ValidateAndCanonicalizeDirectory(canonicalRepoRoot);
        var validatedDir = RepoPathGuard.ValidateAndCanonicalizeDirectory(workingDirectory);

        var isSameAsRoot = string.Equals(validatedDir, validatedRoot, RepoPathGuard.PathComparison);
        if (!isSameAsRoot && !RepoPathGuard.IsUnderRoot(validatedRoot, validatedDir))
        {
            throw new InvalidOperationException(
                $"Command working directory '{validatedDir}' must be within the repository root '{validatedRoot}'.");
        }

        if (RepoPathGuard.IsReparsePointOrSymlink(new DirectoryInfo(validatedDir)))
        {
            throw new InvalidOperationException(
                $"Command working directory '{validatedDir}' cannot be a symlink or reparse point.");
        }

        return validatedDir;
    }

    public static void ValidateAllowedCommand(string executable, IReadOnlyList<string> arguments)
    {
        if (string.IsNullOrWhiteSpace(executable))
        {
            throw new InvalidOperationException("Command executable cannot be empty.");
        }

        ArgumentNullException.ThrowIfNull(arguments);
        if (arguments.Count == 0)
        {
            throw new InvalidOperationException($"Command '{executable}' must include allowlisted arguments.");
        }

        foreach (var arg in arguments)
        {
            if (string.IsNullOrWhiteSpace(arg) || ContainsControlCharacters(arg))
            {
                throw new InvalidOperationException("Command arguments contain invalid or control characters.");
            }
        }

        if (string.Equals(executable, "npm", StringComparison.Ordinal))
        {
            var matched = AllowedNpmArgumentLists.Any(allowed =>
                allowed.Length == arguments.Count &&
                allowed.Zip(arguments).All(pair => string.Equals(pair.First, pair.Second, StringComparison.Ordinal)));

            if (!matched)
            {
                throw new InvalidOperationException(
                    $"Disallowed npm command arguments: '{string.Join(' ', arguments)}'.");
            }

            return;
        }

        if (string.Equals(executable, "dotnet", StringComparison.Ordinal))
        {
            if (arguments.Count != 2 || !AllowedDotNetVerbs.Contains(arguments[0]))
            {
                throw new InvalidOperationException(
                    $"Disallowed dotnet command arguments: '{string.Join(' ', arguments)}'.");
            }

            ValidateSafeCsprojFileName(arguments[1]);
            return;
        }

        throw new InvalidOperationException($"Executable '{executable}' is not in the post-update command allowlist.");
    }

    public static string FormatDisplayCommand(string executable, IReadOnlyList<string> arguments) =>
        $"{executable} {string.Join(' ', arguments)}";

    private static void ValidateSafeCsprojFileName(string fileName)
    {
        if (fileName.StartsWith('-') ||
            fileName.Contains("..", StringComparison.Ordinal) ||
            fileName.Contains('/') ||
            fileName.Contains('\\') ||
            !fileName.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Invalid .csproj filename argument '{fileName}'. Expected a single filename without directory separators.");
        }
    }

    private static bool ContainsControlCharacters(string value) =>
        value.IndexOfAny(['\0', '\r', '\n']) >= 0;
}
