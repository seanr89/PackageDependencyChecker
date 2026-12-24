using System.ComponentModel;
using System.Diagnostics;

namespace DepAnalyzer.Api.Services.RepoScanner;

public sealed class NativeDirectoryPickerService : IDirectoryPickerService
{
    private const string DialogPrompt = "Select Local Repository Directory";

    public Task<DirectoryPickResult> PickDirectoryAsync(
        string? initialPath,
        CancellationToken cancellationToken = default)
    {
        var validInitialDir = ResolveValidInitialDirectory(initialPath);

        if (OperatingSystem.IsMacOS())
        {
            return PickMacOsAsync(validInitialDir, cancellationToken);
        }

        if (OperatingSystem.IsWindows())
        {
            return PickWindowsAsync(validInitialDir, cancellationToken);
        }

        if (OperatingSystem.IsLinux())
        {
            return PickLinuxAsync(validInitialDir, cancellationToken);
        }

        throw new PlatformNotSupportedException(
            "Native directory selection is not supported on this operating system. Enter the directory path manually.");
    }

    private static string? ResolveValidInitialDirectory(string? initialPath)
    {
        if (string.IsNullOrWhiteSpace(initialPath) || initialPath.Contains('\0'))
        {
            return null;
        }

        try
        {
            var fullPath = Path.GetFullPath(initialPath.Trim());
            return Directory.Exists(fullPath) ? fullPath : null;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<DirectoryPickResult> PickMacOsAsync(
        string? initialDir,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo("osascript")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        if (initialDir is not null)
        {
            startInfo.ArgumentList.Add("-e");
            startInfo.ArgumentList.Add(
                "on run argv\n" +
                "  set defaultLoc to POSIX file (item 1 of argv)\n" +
                $"  POSIX path of (choose folder with prompt \"{DialogPrompt}\" default location defaultLoc)\n" +
                "end run");
            startInfo.ArgumentList.Add("--");
            startInfo.ArgumentList.Add(initialDir);
        }
        else
        {
            startInfo.ArgumentList.Add("-e");
            startInfo.ArgumentList.Add($"POSIX path of (choose folder with prompt \"{DialogPrompt}\")");
        }

        var (exitCode, stdout, stderr) = await RunProcessAsync(startInfo, cancellationToken);

        if (exitCode == 0)
        {
            return BuildSelectedResult(stdout);
        }

        if (stderr.Contains("User canceled", StringComparison.OrdinalIgnoreCase) ||
            stderr.Contains("(-128)", StringComparison.Ordinal))
        {
            return new DirectoryPickResult(Cancelled: true, RepoPath: null);
        }

        throw new InvalidOperationException(
            string.IsNullOrWhiteSpace(stderr)
                ? "Failed to open the macOS folder picker."
                : $"Failed to open the macOS folder picker: {stderr.Trim()}");
    }

    private static async Task<DirectoryPickResult> PickWindowsAsync(
        string? initialDir,
        CancellationToken cancellationToken)
    {
        const string script = """
            Add-Type -AssemblyName System.Windows.Forms
            $dialog = New-Object System.Windows.Forms.FolderBrowserDialog
            $dialog.Description = 'Select Local Repository Directory'
            $dialog.UseDescriptionForTitle = $true
            if ($env:DEPANALYZER_INITIAL_PATH -and (Test-Path -LiteralPath $env:DEPANALYZER_INITIAL_PATH -PathType Container)) {
                $dialog.SelectedPath = $env:DEPANALYZER_INITIAL_PATH
            }
            $result = $dialog.ShowDialog()
            if ($result -eq [System.Windows.Forms.DialogResult]::OK) {
                [Console]::Out.Write($dialog.SelectedPath)
            } else {
                exit 1
            }
            """;

        var startInfo = new ProcessStartInfo("powershell")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-NonInteractive");
        startInfo.ArgumentList.Add("-STA");
        startInfo.ArgumentList.Add("-Command");
        startInfo.ArgumentList.Add(script);

        if (initialDir is not null)
        {
            startInfo.Environment["DEPANALYZER_INITIAL_PATH"] = initialDir;
        }

        var (exitCode, stdout, stderr) = await RunProcessAsync(startInfo, cancellationToken);

        if (exitCode == 0)
        {
            return BuildSelectedResult(stdout);
        }

        if (exitCode == 1 && string.IsNullOrWhiteSpace(stderr))
        {
            return new DirectoryPickResult(Cancelled: true, RepoPath: null);
        }

        throw new InvalidOperationException(
            string.IsNullOrWhiteSpace(stderr)
                ? "Failed to open the Windows folder picker."
                : $"Failed to open the Windows folder picker: {stderr.Trim()}");
    }

    private static async Task<DirectoryPickResult> PickLinuxAsync(
        string? initialDir,
        CancellationToken cancellationToken)
    {
        var zenityStartInfo = new ProcessStartInfo("zenity")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        zenityStartInfo.ArgumentList.Add("--file-selection");
        zenityStartInfo.ArgumentList.Add("--directory");
        zenityStartInfo.ArgumentList.Add($"--title={DialogPrompt}");
        if (initialDir is not null)
        {
            zenityStartInfo.ArgumentList.Add(
                $"--filename={Path.TrimEndingDirectorySeparator(initialDir)}/");
        }

        try
        {
            var (exitCode, stdout, _) = await RunProcessAsync(zenityStartInfo, cancellationToken);
            if (exitCode == 0)
            {
                return BuildSelectedResult(stdout);
            }

            if (exitCode == 1)
            {
                return new DirectoryPickResult(Cancelled: true, RepoPath: null);
            }
        }
        catch (Win32Exception)
        {
            // zenity not installed; fall back to kdialog.
        }

        var kdialogStartInfo = new ProcessStartInfo("kdialog")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        kdialogStartInfo.ArgumentList.Add("--getexistingdirectory");
        kdialogStartInfo.ArgumentList.Add(initialDir ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        kdialogStartInfo.ArgumentList.Add("--title");
        kdialogStartInfo.ArgumentList.Add(DialogPrompt);

        try
        {
            var (exitCode, stdout, _) = await RunProcessAsync(kdialogStartInfo, cancellationToken);
            if (exitCode == 0)
            {
                return BuildSelectedResult(stdout);
            }

            if (exitCode == 1)
            {
                return new DirectoryPickResult(Cancelled: true, RepoPath: null);
            }
        }
        catch (Win32Exception)
        {
            // Neither zenity nor kdialog is installed.
        }

        throw new PlatformNotSupportedException(
            "No native directory picker (zenity or kdialog) is available on this system. Enter the directory path manually.");
    }

    private static DirectoryPickResult BuildSelectedResult(string rawOutput)
    {
        var trimmed = rawOutput.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return new DirectoryPickResult(Cancelled: true, RepoPath: null);
        }

        var normalized = Path.TrimEndingDirectorySeparator(trimmed);
        if (string.IsNullOrEmpty(normalized))
        {
            normalized = trimmed;
        }

        return new DirectoryPickResult(Cancelled: false, RepoPath: normalized);
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunProcessAsync(
        ProcessStartInfo startInfo,
        CancellationToken cancellationToken)
    {
        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Unable to start '{startInfo.FileName}'.");

        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);

        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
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
                // Ignore cleanup errors when request is cancelled.
            }

            throw;
        }

        return (process.ExitCode, await stdoutTask, await stderrTask);
    }
}
