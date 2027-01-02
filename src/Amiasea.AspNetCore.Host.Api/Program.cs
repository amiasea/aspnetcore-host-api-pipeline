using Azure.Data.AppConfiguration;
using Azure.Identity;
using HotChocolate.Execution.Configuration;
using Microsoft.Extensions.Configuration.AzureAppConfiguration;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Primitives;
using Wolverine;

var builder = WebApplication.CreateBuilder(args);
LoadResourceSettings(builder.Configuration);

var startupTimeout = TimeSpan.FromSeconds(builder.Configuration.GetValue("Api:StartupTimeoutSeconds", 120));
var startupRetryInterval = TimeSpan.FromSeconds(builder.Configuration.GetValue("Api:StartupRetryIntervalSeconds", 2));

var connectionString = builder.Configuration["AppConfiguration:ConnectionString"];
var endpoint = builder.Configuration["AppConfiguration:Endpoint"];

if (!string.IsNullOrWhiteSpace(connectionString))
{
    var client = new ConfigurationClient(connectionString);
    await EnsureAppConfigurationAsync(client);
    builder.Configuration.AddAzureAppConfiguration(options =>
    {
        options.Connect(connectionString);
    });
}
else if (!string.IsNullOrWhiteSpace(endpoint) && Uri.TryCreate(endpoint, UriKind.Absolute, out var uri))
{
    var client = new ConfigurationClient(uri, new DefaultAzureCredential());
    await EnsureAppConfigurationAsync(client);
    builder.Configuration.AddAzureAppConfiguration(options =>
    {
        options.Connect(uri, new DefaultAzureCredential());
    });
}
else
{
    throw new InvalidOperationException(
        "App Configuration is not configured. Set AppConfiguration:ConnectionString or AppConfiguration:Endpoint.");
}

builder.Host.UseWolverine();

// Capabilities register their own health checks (domain-specific checks, not
// just forwarded connectivity). The endpoint below exposes them so orchestrators
// can probe them; this host retries until they are healthy. Aspire advances the
// subscribed signal while an upstream workflow or resource is still starting.
builder.Services.AddHealthChecks();

var app = builder.Build();

await WaitForHealthyAsync(
    app.Services,
    startupTimeout,
    startupRetryInterval,
    builder.Configuration,
    "Amiasea:StartupRetrySignals:Api",
    CancellationToken.None);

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

static async Task EnsureAppConfigurationAsync(ConfigurationClient client)
{
    try
    {
        await client.GetConfigurationSettingAsync("Agents:SearchCampaign:Discovery:PromptTemplate");
    }
    catch (Exception ex)
    {
        throw new InvalidOperationException(
            "App Configuration is not available; startup must fail fast rather than retry.", ex);
    }
}

static void LoadResourceSettings(ConfigurationManager configuration)
{
    var settingsPath = configuration["Amiasea:ResourceSettingsPath"];
    if (!string.IsNullOrWhiteSpace(settingsPath))
    {
        configuration.AddJsonFile(settingsPath, optional: false, reloadOnChange: false);
    }

    configuration.AddEnvironmentVariables();
}

static async Task WaitForHealthyAsync(
    IServiceProvider services,
    TimeSpan timeout,
    TimeSpan interval,
    IConfiguration configuration,
    string keepTryingSignalKey,
    CancellationToken cancellationToken)
{
    if (timeout <= TimeSpan.Zero || interval <= TimeSpan.Zero)
    {
        throw new InvalidOperationException("API startup timeout and retry interval must be greater than zero.");
    }

    var healthCheckService = services.GetRequiredService<HealthCheckService>();
    var windowStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
    using var signalSubscription = SubscribeToKeepTryingSignal(
        configuration,
        keepTryingSignalKey,
        () => Interlocked.Exchange(ref windowStartedAt, System.Diagnostics.Stopwatch.GetTimestamp()));

    while (true)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var currentWindowStartedAt = Interlocked.Read(ref windowStartedAt);
        if (System.Diagnostics.Stopwatch.GetElapsedTime(currentWindowStartedAt) >= timeout)
        {
            var finalReport = await healthCheckService.CheckHealthAsync(cancellationToken);
            if (finalReport.Status == HealthStatus.Healthy)
            {
                return;
            }

            var diagnostics = string.Join(
                Environment.NewLine,
                finalReport.Entries.Select(entry =>
                    $"  {entry.Key}: {entry.Value.Status} - {entry.Value.Description}" +
                    (entry.Value.Exception is null ? string.Empty : $"{Environment.NewLine}    {entry.Value.Exception.Message}")));
            throw new InvalidOperationException(
                $"API dependencies did not become healthy within the {timeout} startup retry window, " +
                $"and Aspire has not signaled that they are still starting.{Environment.NewLine}{diagnostics}");
        }

        var report = await healthCheckService.CheckHealthAsync(cancellationToken);
        if (report.Status == HealthStatus.Healthy)
        {
            return;
        }

        var remaining = timeout - System.Diagnostics.Stopwatch.GetElapsedTime(
            Interlocked.Read(ref windowStartedAt));
        if (remaining > TimeSpan.Zero)
        {
            await Task.Delay(interval < remaining ? interval : remaining, cancellationToken);
        }
    }
}

static IDisposable? SubscribeToKeepTryingSignal(
    IConfiguration configuration,
    string signalKey,
    Action resetRetryWindow)
{
    var lastSignal = configuration.GetValue<long>(signalKey);
    return ChangeToken.OnChange(
        configuration.GetReloadToken,
        () =>
        {
            var currentSignal = configuration.GetValue<long>(signalKey);
            while (true)
            {
                var previousSignal = Interlocked.Read(ref lastSignal);
                if (currentSignal <= previousSignal)
                {
                    return;
                }

                if (Interlocked.CompareExchange(ref lastSignal, currentSignal, previousSignal) == previousSignal)
                {
                    resetRetryWindow();
                    return;
                }
            }
        });
}