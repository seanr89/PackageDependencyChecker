namespace DepAnalyzer.Api.Services.RepoScanner;

public sealed record DirectoryPickResult(bool Cancelled, string? RepoPath);

public interface IDirectoryPickerService
{
    Task<DirectoryPickResult> PickDirectoryAsync(
        string? initialPath,
        CancellationToken cancellationToken = default);
}
