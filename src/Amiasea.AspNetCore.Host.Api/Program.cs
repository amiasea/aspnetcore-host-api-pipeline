using Azure.Identity;
using HotChocolate.Execution.Configuration;
using Microsoft.Extensions.Configuration.AzureAppConfiguration;
using Microsoft.Extensions.Options;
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

await app.RunWithGraphQLCommandsAsync(args);