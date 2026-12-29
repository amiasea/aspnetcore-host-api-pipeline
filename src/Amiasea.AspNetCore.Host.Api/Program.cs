using Azure.Identity;
using HotChocolate.Execution.Configuration;
using Microsoft.Extensions.Configuration.AzureAppConfiguration;
using Microsoft.Extensions.Options;
using Quartz;
using Wolverine;

var builder = WebApplication.CreateBuilder(args);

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

// Quartz scheduler hosted in this process, configured from the "Quartz"
// configuration section (seeded into App Configuration by the AppHost).
// Capabilities register their jobs and triggers through the same service collection.
builder.AddQuartz();
builder.AddQuartzHostedService();

// Capability modules contribute health checks through the same service
// collection (e.g. database and messaging connectivity). The endpoint
// below exposes them so orchestrators can probe real dependency health.
builder.Services.AddHealthChecks();

var app = builder.Build();

var schemaNames = app.Services
    .GetServices<IConfigureOptions<RequestExecutorSetup>>()
    .OfType<ConfigureNamedOptions<RequestExecutorSetup>>()
    .Select(options => options.Name)
    .OfType<string>()
    .Distinct(StringComparer.Ordinal);

foreach (var schemaName in schemaNames)
{
    app.MapGraphQL(schemaName: schemaName);
}

app.MapHealthChecks("/health");

await app.RunWithGraphQLCommandsAsync(args);