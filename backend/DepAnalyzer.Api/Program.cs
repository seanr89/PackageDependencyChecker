using System.Text.Json;
using DepAnalyzer.Api.Configuration;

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
builder.Services.AddProblemDetails();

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

app.Run();

public partial class Program;
