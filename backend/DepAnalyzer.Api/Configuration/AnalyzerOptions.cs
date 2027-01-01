namespace DepAnalyzer.Api.Configuration;

public sealed class AnalyzerOptions
{
    public const string SectionName = "Analyzer";

    public int MaxConcurrentRequests { get; set; } = 8;
    public int PackageCacheTtlMinutes { get; set; } = 15;
    public int AnalysisRetentionMinutes { get; set; } = 60;
    public int MaxTransitiveChangelogLookups { get; set; } = 25;
    public int MaxFilesToScan { get; set; } = 5000;
    public long MaxFileSizeBytes { get; set; } = 1_048_576;
    public int MaxUsageLocationsPerPackage { get; set; } = 20;
    public int StaleThresholdMonths { get; set; } = 24;
    public bool EnableExternalHealthLookups { get; set; } = true;
    public int HealthCacheTtlMinutes { get; set; } = 60;
    public int MaxHealthLookups { get; set; } = 50;
    public bool EnableExploitabilityEnrichment { get; set; } = true;
    public int KevCacheTtlMinutes { get; set; } = 1440;
    public int EpssCacheTtlMinutes { get; set; } = 360;
    public int PostUpdateCommandTimeoutSeconds { get; set; } = 180;
    public int MaxPostUpdateOutputBytes { get; set; } = 262_144;
    public string[] AllowedCorsOrigins { get; set; } = [];
    public string? FrontendDistPath { get; set; }
}
