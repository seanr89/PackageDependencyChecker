using System.Net;
using System.Text.Json;
using DepAnalyzer.Api.Configuration;
using DepAnalyzer.Api.Endpoints;
using DepAnalyzer.Api.Services.Advisories;
using DepAnalyzer.Api.Services.Changelogs;
using DepAnalyzer.Api.Services.Jobs;
using DepAnalyzer.Api.Services.Parsers;
using DepAnalyzer.Api.Services.Registries;
using DepAnalyzer.Api.Services.Reporting;
using DepAnalyzer.Api.Services.RepoScanner;
using DepAnalyzer.Api.Services.Scoring;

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
builder.Services.AddHttpClient(OsvAdvisoryClient.HttpClientName);
builder.Services.AddHttpClient(GitHubChangelogAnalyzer.HttpClientName);
builder.Services.AddProblemDetails();

builder.Services.AddSingleton<IManifestParser, NpmManifestParser>();
builder.Services.AddSingleton<IManifestParser, NuGetManifestParser>();
builder.Services.AddSingleton<IRegistryClient, NpmRegistryClient>();
builder.Services.AddSingleton<IRegistryClient, NuGetRegistryClient>();
builder.Services.AddSingleton<IAdvisoryClient, OsvAdvisoryClient>();
builder.Services.AddSingleton<IChangelogAnalyzer, GitHubChangelogAnalyzer>();
builder.Services.AddSingleton<IRiskScoringEngine, RiskScoringEngine>();
builder.Services.AddSingleton<IReportGenerator, ReportGenerator>();
builder.Services.AddSingleton<IRepoDiscoveryService, RepoDiscoveryService>();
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

app.MapGet("/api/health", () => Results.Ok(new { status = "ok" }));
app.MapAnalysisEndpoints();
app.MapRepoEndpoints();
app.MapReportEndpoints();

app.Run();

public partial class Program;
