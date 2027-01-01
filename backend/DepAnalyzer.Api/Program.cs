using System.Net;
using System.Text.Json;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Options;
using DepAnalyzer.Api.Configuration;
using DepAnalyzer.Api.Endpoints;
using DepAnalyzer.Api.Services.Advisories;
using DepAnalyzer.Api.Services.Changelogs;
using DepAnalyzer.Api.Services.Git;
using DepAnalyzer.Api.Services.Health;
using DepAnalyzer.Api.Services.Jobs;
using DepAnalyzer.Api.Services.Parsers;
using DepAnalyzer.Api.Services.Registries;
using DepAnalyzer.Api.Services.Reporting;
using DepAnalyzer.Api.Services.RepoScanner;
using DepAnalyzer.Api.Services.Scoring;
using DepAnalyzer.Api.Services.Updates;

const string CorsPolicyName = "FrontendCors";

var builder = WebApplication.CreateBuilder(args);

var analyzerSection = builder.Configuration.GetSection(AnalyzerOptions.SectionName);
var analyzerOptions = analyzerSection.Get<AnalyzerOptions>() ?? new AnalyzerOptions();
var allowedOrigins = analyzerOptions.AllowedCorsOrigins.Length > 0
    ? analyzerOptions.AllowedCorsOrigins
    : ["http://localhost:5173"];

builder.Services.Configure<AnalyzerOptions>(analyzerSection);
builder.Services.AddMemoryCache();
builder.Services.AddHttpClient();
builder.Services.AddHttpClient(RegistryHttpClientNames.Npm);
builder.Services.AddHttpClient(RegistryHttpClientNames.NuGet)
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
    {
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
    });
builder.Services.AddHttpClient(RegistryHttpClientNames.Docker);
builder.Services.AddHttpClient(OsvAdvisoryClient.HttpClientName);
builder.Services.AddHttpClient(ExploitabilityEnrichmentClient.KevHttpClientName, client =>
    {
        client.Timeout = TimeSpan.FromSeconds(20);
    })
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
    {
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
    });
builder.Services.AddHttpClient(ExploitabilityEnrichmentClient.EpssHttpClientName, client =>
    {
        client.Timeout = TimeSpan.FromSeconds(20);
    })
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
    {
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
    });
builder.Services.AddHttpClient(GitHubChangelogAnalyzer.HttpClientName);
builder.Services.AddHttpClient(PackageHealthAnalyzer.ScorecardHttpClientName);
builder.Services.AddProblemDetails();

builder.Services.AddSingleton<IManifestParser, NpmManifestParser>();
builder.Services.AddSingleton<IManifestParser, NuGetManifestParser>();
builder.Services.AddSingleton<IManifestParser, DockerfileManifestParser>();
builder.Services.AddSingleton<IRegistryClient, NpmRegistryClient>();
builder.Services.AddSingleton<IRegistryClient, NuGetRegistryClient>();
builder.Services.AddSingleton<IRegistryClient, DockerRegistryClient>();
builder.Services.AddSingleton<IAdvisoryClient, OsvAdvisoryClient>();
builder.Services.AddSingleton<IAdvisoryEnrichmentClient, ExploitabilityEnrichmentClient>();
builder.Services.AddSingleton<IChangelogAnalyzer, GitHubChangelogAnalyzer>();
builder.Services.AddSingleton<IPackageHealthAnalyzer, PackageHealthAnalyzer>();
builder.Services.AddSingleton<IRiskScoringEngine, RiskScoringEngine>();
builder.Services.AddSingleton<IUpdateRollbackStore, UpdateRollbackStore>();
builder.Services.AddSingleton<ICommandExecutionRunner, ProcessCommandExecutionRunner>();
builder.Services.AddSingleton<IPostUpdateVerificationService, PostUpdateVerificationService>();
builder.Services.AddSingleton<IPackageUpdaterService, PackageUpdaterService>();
builder.Services.AddSingleton<IGitCommandRunner, ProcessGitCommandRunner>();
builder.Services.AddSingleton<IGitWorkflowService, GitWorkflowService>();
builder.Services.AddSingleton<IReportGenerator, ReportGenerator>();
builder.Services.AddSingleton<IRepoDiscoveryService, RepoDiscoveryService>();
builder.Services.AddSingleton<IDirectoryPickerService, NativeDirectoryPickerService>();
builder.Services.AddSingleton<IUsageScanner, LocalUsageScanner>();
builder.Services.AddSingleton<IAnalysisJobStore, AnalysisJobStore>();
builder.Services.AddSingleton<AnalysisJobRunner>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<AnalysisJobRunner>());

builder.Services.AddCors(options =>
{
    options.AddPolicy(CorsPolicyName, policy =>
    {
        policy.WithOrigins(allowedOrigins)
            .AllowAnyHeader()
            .AllowAnyMethod();
    });
});

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
    options.SerializerOptions.DictionaryKeyPolicy = null;
});

var app = builder.Build();

app.UseExceptionHandler();
app.UseCors(CorsPolicyName);

var resolvedFrontendDistPath = ResolveFrontendDistPath(
    app.Services.GetRequiredService<IOptions<AnalyzerOptions>>().Value.FrontendDistPath,
    app.Environment.ContentRootPath);

string? indexHtmlPath = null;
if (resolvedFrontendDistPath is not null)
{
    indexHtmlPath = Path.Combine(resolvedFrontendDistPath, "index.html");
    var fileProvider = new PhysicalFileProvider(resolvedFrontendDistPath);
    app.Lifetime.ApplicationStopping.Register(fileProvider.Dispose);

    app.UseDefaultFiles(new DefaultFilesOptions
    {
        FileProvider = fileProvider
    });
    app.UseStaticFiles(new StaticFileOptions
    {
        FileProvider = fileProvider
    });
}

app.MapGet("/api/health", () => Results.Ok(new { status = "ok" }));
app.MapAnalysisEndpoints();
app.MapRepoEndpoints();
app.MapReportEndpoints();

if (indexHtmlPath is not null)
{
    app.MapFallback(async context =>
    {
        if (context.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase) ||
            (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method)))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        context.Response.ContentType = "text/html; charset=utf-8";
        if (HttpMethods.IsGet(context.Request.Method))
        {
            await context.Response.SendFileAsync(indexHtmlPath);
        }
    });
}

app.Run();

static string? ResolveFrontendDistPath(string? configuredPath, string contentRootPath)
{
    if (!string.IsNullOrWhiteSpace(configuredPath))
    {
        var fullConfiguredPath = Path.GetFullPath(configuredPath, contentRootPath);
        return IsValidSpaDirectory(fullConfiguredPath) ? fullConfiguredPath : null;
    }

    string[] candidates =
    [
        Path.GetFullPath(Path.Combine(contentRootPath, "../../frontend/dist")),
        Path.Combine(contentRootPath, "wwwroot")
    ];

    return candidates.FirstOrDefault(IsValidSpaDirectory);
}

static bool IsValidSpaDirectory(string directoryPath) =>
    Directory.Exists(directoryPath) && File.Exists(Path.Combine(directoryPath, "index.html"));

public partial class Program;
