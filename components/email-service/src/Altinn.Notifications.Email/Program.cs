using System.Reflection;
using System.Text.Json.Serialization;

using Altinn.Notifications.Email.Configuration;
using Altinn.Notifications.Email.Core.Configuration;
using Altinn.Notifications.Email.Health;
using Altinn.Notifications.Email.Integrations.Configuration;
using Altinn.Notifications.Email.Integrations.Extensions;
using Altinn.Notifications.Shared.Extensions;
using Altinn.Notifications.Shared.Health;
using Altinn.Notifications.Shared.Telemetry;

using Azure.Identity;
using Azure.Monitor.OpenTelemetry.Exporter;
using Azure.Security.KeyVault.Secrets;

using Microsoft.Extensions.FileProviders;

using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

using Swashbuckle.AspNetCore.Filters;
using Swashbuckle.AspNetCore.SwaggerGen;

ILogger logger;
const string AppInsightsKeyName = "ApplicationInsights--ConnectionString";
string applicationInsightsConnectionString = string.Empty;

WebApplicationBuilder appBuilder = WebApplication.CreateBuilder(args);

ConfigureWebHostCreationLogging();

await SetConfigurationProviders(appBuilder.Configuration);

ConfigureApplicationLogging(appBuilder.Logging);

ConfigureServices(appBuilder.Services, appBuilder.Configuration);

appBuilder.Services.AddEndpointsApiExplorer();
appBuilder.Services.AddSwaggerGen(c =>
{
    IncludeXmlComments(c);
    c.EnableAnnotations();
    c.OperationFilter<AddResponseHeadersFilter>();
});

var app = appBuilder.Build();

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

Configure();

await app.RunAsync();

void ConfigureWebHostCreationLogging()
{
    var logFactory = LoggerFactory.Create(logBuilder =>
    {
        logBuilder
            .AddFilter("Altinn.Notifications.Email.Program", LogLevel.Debug)
            .AddConsole();
    });

    logger = logFactory.CreateLogger<Program>();
}

async Task SetConfigurationProviders(ConfigurationManager config)
{
    if (Directory.Exists("/altinn-appsettings"))
    {
        IFileProvider fileProvider = new PhysicalFileProvider("/altinn-appsettings");
        config.AddJsonFile(fileProvider, "altinn-dbsettings-secret.json", optional: true, reloadOnChange: true);
    }
    else
    {
        logger.LogWarning("Expected directory \"/altinn-appsettings\" not found.");
    }

    await ConnectToKeyVaultAndSetApplicationInsights(config);
}

async Task ConnectToKeyVaultAndSetApplicationInsights(ConfigurationManager config)
{
    KeyVaultSettings keyVaultSettings = new();
    config.GetSection("kvSetting").Bind(keyVaultSettings);

    if (!string.IsNullOrEmpty(keyVaultSettings.ClientId) &&
        !string.IsNullOrEmpty(keyVaultSettings.TenantId) &&
        !string.IsNullOrEmpty(keyVaultSettings.ClientSecret) &&
        !string.IsNullOrEmpty(keyVaultSettings.SecretUri))
    {
        logger.LogInformation("Program // Configure key vault client // App");
        Environment.SetEnvironmentVariable("AZURE_CLIENT_ID", keyVaultSettings.ClientId);
        Environment.SetEnvironmentVariable("AZURE_CLIENT_SECRET", keyVaultSettings.ClientSecret);
        Environment.SetEnvironmentVariable("AZURE_TENANT_ID", keyVaultSettings.TenantId);
        var azureCredentials = new DefaultAzureCredential();

        config.AddAzureKeyVault(new Uri(keyVaultSettings.SecretUri), azureCredentials);

        SecretClient client = new(new Uri(keyVaultSettings.SecretUri), azureCredentials);

        KeyVaultSecret keyVaultSecret = await client.GetSecretAsync(AppInsightsKeyName);
        applicationInsightsConnectionString = keyVaultSecret.Value;
    }
}

static void ConfigureApplicationLogging(ILoggingBuilder logging)
{
    logging.AddOpenTelemetry(builder =>
    {
       builder.IncludeFormattedMessage = true;
       builder.IncludeScopes = true; 
    });
}

void ConfigureServices(IServiceCollection services, ConfigurationManager configuration)
{
    var attributes = new List<KeyValuePair<string, object>>(2)
    {
        KeyValuePair.Create("service.name", (object)"platform-notifications-email"),
    };

    services.AddHttpContextAccessor();

    services.AddOpenTelemetry()
        .ConfigureResource(resourceBuilder => resourceBuilder.AddAttributes(attributes))
        .WithMetrics(metrics => 
        {
            metrics.AddAspNetCoreInstrumentation();
            metrics.AddMeter(
                "Microsoft.AspNetCore.Hosting",
                "Microsoft.AspNetCore.Server.Kestrel",
                "System.Net.Http");
        })
        .WithTracing(tracing => 
        {
            if (appBuilder.Environment.IsDevelopment())
            {
                tracing.SetSampler(new AlwaysOnSampler());
            }

            tracing.AddAspNetCoreInstrumentation();
            tracing.AddProcessor<RequestFilterProcessor>();
            tracing.AddProcessor<WolverineActivityNameProcessor>();
            tracing.AddHttpClientInstrumentation();
            tracing.AddSource("Wolverine");
        });

    AddAzureMonitorTelemetryExporters(configuration, services, applicationInsightsConnectionString);

    services.AddControllers()
        .AddJsonOptions(options =>
        {
            options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
        });
    services.AddHealthChecks()
        .AddCheck<HealthCheck>("notifications_emails_health_check", tags: [HealthCheckTags.Live])
        .AddLifecycleHealthChecks();
    services.AddGracefulShutdown();
    services.AddCoreServices(configuration);
    services.AddHealthCheckMetricsPublisher();
    services.AddIntegrationServices(configuration);
    services.AddWolverineServices(configuration, appBuilder.Environment);
}

static void AddAzureMonitorTelemetryExporters(ConfigurationManager config, IServiceCollection services, string applicationInsightsConnectionString)
{
    var otelEndpoint = config.GetValue<string>("OtelSettings:Endpoint");
    if (!string.IsNullOrEmpty(otelEndpoint))
    {
        services.ConfigureOpenTelemetryTracerProvider(tracing => tracing.AddOtlpExporter(otlpOptions =>
        {
            otlpOptions.Endpoint = new Uri(otelEndpoint); // e.g. http://jaeger:4317
        }));
    }
    else if (!string.IsNullOrEmpty(config["OTEL_EXPORTER_OTLP_ENDPOINT"]))
    {
        // UseOtlpExporter throws if combined with the signal-specific exporter above.
        services.AddOpenTelemetry().UseOtlpExporter();
    }

    if (string.IsNullOrEmpty(applicationInsightsConnectionString) || config.GetValue<bool>("ApplicationInsights:Disable"))
    {
        return;
    }

    services.Configure<OpenTelemetryLoggerOptions>(logging => logging.AddAzureMonitorLogExporter(o =>
    {
        o.ConnectionString = applicationInsightsConnectionString;
        o.SamplingRatio = 1.0f;
        o.TracesPerSecond = null;
        o.EnableTraceBasedLogsSampler = false;
    }));
    services.ConfigureOpenTelemetryMeterProvider(metrics => metrics.AddAzureMonitorMetricExporter(o =>
    {
        o.ConnectionString = applicationInsightsConnectionString;
        o.SamplingRatio = 1.0f;
        o.TracesPerSecond = null;
        o.EnableTraceBasedLogsSampler = false;
    }));
    services.ConfigureOpenTelemetryTracerProvider(tracing => tracing.AddAzureMonitorTraceExporter(o =>
    {
        o.ConnectionString = applicationInsightsConnectionString;
        o.SamplingRatio = 1.0f;
        o.TracesPerSecond = null;
        o.EnableTraceBasedLogsSampler = false;
    }));
}

void Configure()
{
    app.UseAuthorization();
    app.MapControllers();
    app.MapNotificationsHealthEndpoints();
}

void IncludeXmlComments(SwaggerGenOptions swaggerGenOptions)
{
    try
    {
        string xmlFile = $"{Assembly.GetExecutingAssembly().GetName().Name}.xml";
        string xmlPath = Path.Combine(AppContext.BaseDirectory, xmlFile);
        swaggerGenOptions.IncludeXmlComments(xmlPath);
    }
    catch (Exception e)
    {
        logger.LogWarning(e, "Program // Exception when attempting to include the XML comments file(s).");
    }
}
