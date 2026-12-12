using System.Reflection;

using Altinn.Notifications.Shared.Extensions;
using Altinn.Notifications.Shared.Health;
using Altinn.Notifications.Shared.Telemetry;
using Altinn.Notifications.Sms.Configuration;
using Altinn.Notifications.Sms.Core.Configuration;
using Altinn.Notifications.Sms.Health;
using Altinn.Notifications.Sms.Integrations.Configuration;
using Altinn.Notifications.Sms.Integrations.Extensions;
using Azure.Identity;
using Azure.Monitor.OpenTelemetry.Exporter;
using Azure.Security.KeyVault.Secrets;

using Microsoft.AspNetCore.Authentication;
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

// Configure the HTTP request pipeline.
// This PR is just a test to verify working .NET analysis for a PR that is based on a branch that is not main. 
Console.WriteLine("This is a test to verify working .NET analysis for a PR that is based on a branch that is not main.");

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI(c => 
    {
        c.SwaggerEndpoint("/swagger/v1/swagger.json", "Altinn Notifications SMS API V1");
        c.RoutePrefix = string.Empty;
    });
}

Configure();

await app.RunAsync();

void ConfigureWebHostCreationLogging()
{
    var logFactory = LoggerFactory.Create(logBuilder =>
    {
        logBuilder
            .AddFilter("Altinn.Notifications.Sms.Program", LogLevel.Debug)
            .AddConsole();
    });

    logger = logFactory.CreateLogger<Program>();
}

async Task SetConfigurationProviders(ConfigurationManager config)
{
    if (Directory.Exists("/altinn-appsettings"))
    {
        logger.LogWarning("Reading altinn-dbsettings-secret.json.");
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
    SmsDeliveryReportSettings? smsDeliveryReportSettings = configuration.GetSection(nameof(SmsDeliveryReportSettings)).Get<SmsDeliveryReportSettings>();

    if (smsDeliveryReportSettings == null)
    {
        throw new ArgumentNullException(nameof(configuration), "Required delivery report settings is missing from application configuration");
    }

    var attributes = new List<KeyValuePair<string, object>>(2)
    {
        KeyValuePair.Create("service.name", (object)"platform-notifications-sms"),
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
            tracing.AddHttpClientInstrumentation();
            tracing.AddProcessor<RequestFilterProcessor>();
            tracing.AddProcessor<WolverineActivityNameProcessor>();
            tracing.AddSource("Wolverine");
        });

    AddAzureMonitorTelemetryExporters(configuration, services, applicationInsightsConnectionString);

    services.AddSingleton(smsDeliveryReportSettings);
    services.AddControllers();
    services.AddHealthChecks()
        .AddCheck<HealthCheck>("notifications_sms_health_check", tags: [HealthCheckTags.Live])
        .AddLifecycleHealthChecks();
    services.AddGracefulShutdown();
    services.AddHealthCheckMetricsPublisher();

    services.AddCoreServices();
    services.AddSmsGatewayServices(configuration);
    services.AddWolverineServices(configuration, appBuilder.Environment);

    services.AddAuthentication("BasicAuthentication").AddScheme<AuthenticationSchemeOptions, BasicAuthenticationHandler>("BasicAuthentication", null);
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
