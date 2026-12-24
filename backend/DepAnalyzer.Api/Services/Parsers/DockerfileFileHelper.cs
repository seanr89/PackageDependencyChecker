namespace DepAnalyzer.Api.Services.Parsers;

public static class DockerfileFileHelper
{
    public static bool IsDockerfileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return false;
        }

        var baseName = Path.GetFileName(fileName.Trim());
        if (string.IsNullOrEmpty(baseName))
        {
            return false;
        }

        return string.Equals(baseName, "Dockerfile", StringComparison.OrdinalIgnoreCase)
               || baseName.StartsWith("Dockerfile.", StringComparison.OrdinalIgnoreCase)
               || baseName.EndsWith(".Dockerfile", StringComparison.OrdinalIgnoreCase);
    }
}
