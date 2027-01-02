using Azure.Identity;
using HotChocolate.Execution.Configuration;
using Microsoft.Extensions.Configuration.AzureAppConfiguration;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Wolverine;

var builder = WebApplication.CreateBuilder(args);
LoadResourceSettings(builder.Configuration);

var startupTimeout = TimeSpan.FromSeconds(builder.Configuration.GetValue("Api:StartupTimeoutSeconds", 120));
var startupRetryInterval = TimeSpan.FromSeconds(builder.Configuration.GetValue("Api:StartupRetryIntervalSeconds", 2));

var connectionString = builder.Configuration["AppConfiguration:ConnectionString"];
var endpoint = builder.Configuration["AppConfiguration:Endpoint"];

if (!string.IsNullOrWhiteSpace(connectionString))
{
    builder.Configuration.AddAzureAppConfiguration(options =>
    {
        options.Connect(connectionString);
    });
}
else if (!string.IsNullOrWhiteSpace(endpoint) && Uri.TryCreate(endpoint, UriKind.Absolute, out var uri))
{
    builder.Configuration.AddAzureAppConfiguration(options =>
    {
        options.Connect(uri, new DefaultAzureCredential());
    });
}

builder.Host.UseWolverine();

// Capabilities register their own health checks (domain-specific checks, not
// just forwarded connectivity). The endpoint below exposes them so orchestrators
// can probe them; this host additionally retries until the checks are healthy
// or the startup timeout is exhausted, then fails fast.
builder.Services.AddHealthChecks();

var app = builder.Build();

await WaitForHealthyAsync(app.Services, startupTimeout, startupRetryInterval, CancellationToken.None);

var schemaNames = app.Services
    .GetServices<IConfigureOptions<RequestExecutorSetup>>()
    .OfType<ConfigureNamedOptions<RequestExecutorSetup>>()
    .Select(options => options.Name)
    .OfType<string>()
    .Distinct(StringComparer.Ordinal);

foreach (var schemaName in schemaNames)
{
    app.MapGraphQL(path: $"/graphql/{schemaName}", schemaName: schemaName);
}

app.MapHealthChecks("/health");

await app.RunWithGraphQLCommandsAsync(args);

static void LoadResourceSettings(ConfigurationManager configuration)
{
    var settingsPath = configuration["Amiasea:ResourceSettingsPath"];
    if (string.IsNullOrWhiteSpace(settingsPath))
    {
        return;
    }

    configuration.AddJsonFile(settingsPath, optional: false, reloadOnChange: false);
    configuration.AddEnvironmentVariables();
}

static async Task WaitForHealthyAsync(
    IServiceProvider services,
    TimeSpan timeout,
    TimeSpan interval,
    CancellationToken cancellationToken)
{
    if (timeout <= TimeSpan.Zero || interval <= TimeSpan.Zero)
    {
        throw new InvalidOperationException("API startup timeout and retry interval must be greater than zero.");
    }

    var healthCheckService = services.GetRequiredService<HealthCheckService>();
    var startedAt = System.Diagnostics.Stopwatch.GetTimestamp();

    while (System.Diagnostics.Stopwatch.GetElapsedTime(startedAt) < timeout)
    {
        var report = await healthCheckService.CheckHealthAsync(cancellationToken);
        if (report.Status == HealthStatus.Healthy)
        {
            return;
        }

        var remaining = timeout - System.Diagnostics.Stopwatch.GetElapsedTime(startedAt);
        if (remaining > TimeSpan.Zero)
        {
            await Task.Delay(interval < remaining ? interval : remaining, cancellationToken);
        }
    }

    var finalReport = await healthCheckService.CheckHealthAsync(cancellationToken);
    Console.Error.WriteLine($"Host failed to become healthy within {timeout}.");
    foreach (var entry in finalReport.Entries)
    {
        Console.Error.WriteLine($"  {entry.Key}: {entry.Value.Status} - {entry.Value.Description}");
    }

    Environment.Exit(1);
}