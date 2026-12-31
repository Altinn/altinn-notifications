#:package Aspire.Hosting.AppHost
#:package Aspire.Hosting.Dotnet
#:property AspireUseCliBundle=true
#:project ../src/Altinn.Notifications.Aspire.Hosting/Altinn.Notifications.Aspire.Hosting.csproj

using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using Aspire.Hosting.Dotnet;
using Aspire.Hosting.Publishing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

const string Components = "../../components";

var builder = DistributedApplication.CreateBuilder(args);

string[] projects =
[
    $"{Components}/api/src/Altinn.Notifications/Altinn.Notifications.csproj",
    $"{Components}/email-service/src/Altinn.Notifications.Email/Altinn.Notifications.Email.csproj",
    $"{Components}/sms-service/src/Altinn.Notifications.Sms/Altinn.Notifications.Sms.csproj",
];

// AddDotnetProject builds the services in one coordinated build before they start, so their builds of the shared project do not collide.
// The dashboard lists resources in the order they are added.
var api = AddService("api", projects[0], 5090, "swagger", "altinn-notifications");
var email = AddService("email", projects[1], 5091, "swagger", "altinn-notifications-email");
var sms = AddService("sms", projects[2], 5092, string.Empty, "altinn-notifications-sms");

// The containers are started outside Aspire so they keep running when it stops; the resources only tail their logs.
builder.Configuration
    .AddJsonFile(Path.Combine(builder.AppHostDirectory, "appsettings.json"), optional: true)
    .AddJsonFile(Path.Combine(builder.AppHostDirectory, "appsettings.Local.json"), optional: true);

// docker or podman. Both take the same start, logs and compose commands.
// Without a setting, use the runtime Aspire is set to, or else whichever of docker and podman is running.
var containerRuntime = new[] { builder.Configuration["ContainerRuntime"], builder.Configuration["ASPIRE_CONTAINER_RUNTIME"] }
    .FirstOrDefault(runtime => !string.IsNullOrEmpty(runtime)) ?? DetectContainerRuntime();

if (builder.Configuration.GetValue("Postgres:UseContainer", true))
{
    var postgresContainer = builder.Configuration["Postgres:ContainerName"] ?? "notifications-db";
    StartContainer(".", ["start", postgresContainer]);
    var postgres = builder.AddExecutable("postgres", containerRuntime, ".", "logs", "-f", postgresContainer);
    api.WaitFor(postgres);
}

// The API's connection strings point to 5432. Another port lets the app host use its own database next to an existing one.
var postgresPort = builder.Configuration.GetValue("Postgres:Port", 5432);
if (postgresPort != 5432)
{
    string connectionString = "Host=localhost;Port=" + postgresPort + ";Username={0};Password={{0}};Database=notificationsdb";
    api.WithEnvironment("PostgreSQLSettings__AdminConnectionString", string.Format(connectionString, "platform_notifications_admin"))
        .WithEnvironment("PostgreSQLSettings__ConnectionString", string.Format(connectionString, "platform_notifications"));
}

// The test harness control panel always starts, and the mocks are its children in the dashboard so they fold together under it.
// With TestHarness:Intercept the mocks also hand requests they do not recognise to it, where an operator answers them. With
// Triggers:Enabled it calls the API's trigger endpoints on an interval, like the cron jobs in the cluster, so orders are sent without
// anyone calling /trigger/send* by hand. Off, the jobs start paused and can still be run from its Triggers tab or the dashboard.
// The mocks are wired up by the extensions in tools/src/Altinn.Notifications.Aspire.Hosting.
if (builder.Configuration.GetSection("Simulator").Exists())
{
    throw new InvalidOperationException("The Simulator settings are now TestHarness: Simulator:Enabled is TestHarness:Intercept, and Port and TimeoutSeconds moved as they are. See tools/aspire/README.md.");
}

bool interceptEnabled = builder.Configuration.GetValue("TestHarness:Intercept", false);
bool triggersEnabled = builder.Configuration.GetValue("Triggers:Enabled", true);
var controlPanel = builder.AddTestHarness(
        "testharness-controlpanel",
        builder.Configuration.GetValue("TestHarness:Port", 5096),
        interceptEnabled,
        builder.Configuration.GetValue("TestHarness:TimeoutSeconds", 120))
    .WithTriggers(api, triggersEnabled, builder.Configuration.GetSection("Triggers:Jobs"));

// Values for the Bruno collection that follow from these settings, on top of the test data in aspire.env. See WriteBrunoEnvironment.
Dictionary<string, string> brunoVariables = [];

// The mock token issuer's Basic auth, for Bruno and k6. Its password is generated for the checkout, see WriteClientSecretsAsync.
MockAuthCredentials? tokenCredentials = null;

// mock: the API trusts tokens from a local issuer, so no at23 token is needed. at23: the API validates against at23 as configured in its appsettings.
var authMode = builder.Configuration["Auth:Mode"] ?? "mock";
if (authMode == "mock")
{
    var auth = builder.AddMockAuth("mock-auth", builder.Configuration.GetValue("Auth:Port", 5094), controlPanel);
    api.WithMockAuth(auth);
    controlPanel.WithTestMessageCommands(api, auth);
    tokenCredentials = auth.GetMockAuthCredentials();

    // With at23 these are left out, so Bruno keeps the Altinn test token generator from the user's own .env.
    brunoVariables["TOKEN_GENERATOR_URL"] = "http://localhost:" + builder.Configuration.GetValue("Auth:Port", 5094);
    brunoVariables["TOKEN_BASIC_AUTH_USER"] = tokenCredentials.Username;
}
else if (authMode != "at23")
{
    throw new InvalidOperationException($"Auth:Mode must be 'mock' or 'at23', not '{authMode}'.");
}

// microsoft: Microsoft's emulator and its SQL Server, from tools/asb-emulator/docker-compose.yaml. openservicebus: OpenServiceBus and
// a telemetry collector, from docker-compose.openservicebus.yaml; it reads the same config.json and has an Explorer UI. Both serve /health
// on the HTTP port, which can move if 5300 is taken. The services use AMQP on 5672; ServiceBus:AmqpPort moves it, e.g. to run one
// emulator next to the other, and then the services and the ACS mock get a connection string with that port.
var serviceBusEmulator = builder.Configuration["ServiceBus:Emulator"] ?? "microsoft";
var serviceBusAmqpPort = builder.Configuration.GetValue("ServiceBus:AmqpPort", 5672);
var serviceBusHealthPort = builder.Configuration.GetValue("ServiceBus:HealthPort", 5300);
var serviceBusConfig = Path.Combine(builder.AppHostDirectory, "../asb-emulator/config.json");
IResourceBuilder<ExecutableResource> serviceBus;
int serviceBusAdminPort;
if (serviceBusEmulator == "microsoft")
{
    StartContainer("../asb-emulator", ["compose", "up", "-d"], new()
    {
        ["EMULATOR_HOST_HTTP_PORT"] = serviceBusHealthPort.ToString(),
        ["EMULATOR_HOST_AMQP_PORT"] = serviceBusAmqpPort.ToString(),
    });
    serviceBus = builder.AddExecutable("servicebus", containerRuntime, ".", "logs", "-f", "servicebus-emulator");

    // The Microsoft emulator takes administration client calls on its HTTP port.
    serviceBusAdminPort = serviceBusHealthPort;
}
else if (serviceBusEmulator == "openservicebus")
{
    var explorerPort = builder.Configuration.GetValue("ServiceBus:ExplorerPort", 5400);
    var (otlpEndpoint, otlpApiKey) = AddOpenServiceBusTelemetry();
    Dictionary<string, string> composeVariables = new()
    {
        ["OSB_HOST_AMQP_PORT"] = serviceBusAmqpPort.ToString(),
        ["OSB_HOST_HTTP_PORT"] = serviceBusHealthPort.ToString(),
        ["OSB_HOST_EXPLORER_PORT"] = explorerPort.ToString(),
        ["OSB_OTLP_ENDPOINT"] = otlpEndpoint,
        ["OSB_OTLP_API_KEY"] = otlpApiKey,
    };

    // The default image and its version are in the compose file.
    if (builder.Configuration["ServiceBus:OpenServiceBusImage"] is { Length: > 0 } openServiceBusImage)
    {
        composeVariables["OSB_IMAGE"] = openServiceBusImage;
    }

    StartContainer("../asb-emulator", ["compose", "-f", "docker-compose.openservicebus.yaml", "up", "-d"], composeVariables);
    serviceBus = builder.AddExecutable("servicebus", containerRuntime, ".", "logs", "-f", "openservicebus")
        .WithUrl("http://localhost:" + explorerPort, "Explorer");
    builder.AddExecutable("servicebus-otel", containerRuntime, ".", "logs", "-f", "openservicebus-otel")
        .WithParentRelationship(serviceBus);

    // OpenServiceBus serves the administration API on the AMQP port.
    serviceBusAdminPort = serviceBusAmqpPort;
}
else
{
    throw new InvalidOperationException($"ServiceBus:Emulator must be 'microsoft' or 'openservicebus', not '{serviceBusEmulator}'.");
}

serviceBus
    .WithHttpEndpoint(port: serviceBusHealthPort, targetPort: serviceBusHealthPort, name: "management", isProxied: false)
    .WithHttpHealthCheck("/health", endpointName: "management")
    .WithQueueStatusCommand(serviceBusConfig, serviceBusAdminPort)
    .WithQueueResources(serviceBusConfig, serviceBusAdminPort);

// The services' and the mocks' settings point to the emulator on 127.0.0.1:5672.
string? serviceBusConnectionString = serviceBusAmqpPort == 5672
    ? null
    : $"Endpoint=sb://127.0.0.1:{serviceBusAmqpPort};SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=SAS_KEY_VALUE;UseDevelopmentEmulator=true;";

foreach (var service in new[] { api, email, sms })
{
    service.WaitFor(serviceBus);
    if (serviceBusConnectionString is not null)
    {
        service.WithEnvironment("WolverineSettings__ServiceBusConnectionString", serviceBusConnectionString);
    }
}

// mock: the email service sends to a local ACS mock that checks the request signature, answers by recipient address and puts
// delivery reports on the emulator's queue. It sends a copy of each email and its outcome to the control panel's Inbox tab. real: the email service uses the connection string from its own settings.
var acsMode = builder.Configuration["Acs:Mode"] ?? "mock";
if (acsMode == "mock")
{
    var acs = builder.AddAcsMock("mock-acs", builder.Configuration.GetValue("Acs:Port", 5095), controlPanel)
        .WaitFor(serviceBus);
    if (serviceBusConnectionString is not null)
    {
        acs.WithEnvironment("AcsMockSettings__ServiceBusConnectionString", serviceBusConnectionString);
    }

    email.WithAcsMock(acs);
}
else if (acsMode != "real")
{
    throw new InvalidOperationException($"Acs:Mode must be 'mock' or 'real', not '{acsMode}'.");
}

// SMS goes to a local LinkMobility mock that logs the payloads with the password, recipient numbers and message texts masked.
// Without LinkMobility:Target it is a stub that answers by recipient number and posts delivery reports to sms, so nothing leaves the
// machine and no credentials are needed. With LinkMobility:Interactive every send is held in the control panel until an operator answers.
// It sends a copy of each SMS and its delivery state to the control panel's Phone tab. The copy never holds up the send.
string linkMobilityTarget = builder.Configuration["LinkMobility:Target"] ?? string.Empty;
bool linkMobilityInteractive = builder.Configuration.GetValue("LinkMobility:Interactive", false);
var linkMobility = builder.AddLinkMobilityMock(
    "wiremock-linkmobility",
    builder.Configuration.GetValue("LinkMobility:Port", 5093),
    controlPanel,
    linkMobilityTarget,
    linkMobilityInteractive,
    builder.Configuration.GetValue("LinkMobility:DeliveryReportDelaySeconds", 2));
sms.WithLinkMobilityMock(linkMobility);

// The API's calls to Profile, Register, Authorization, Dialogporten, Maskinporten and condition endpoints go to local mocks.
// Mocks:<system>:Enabled|Port turn a system off or move it.
bool mocksEnabled = builder.Configuration.GetValue("Mocks:Enabled", true);
if (mocksEnabled)
{
    var mocks = builder.AddPlatformMocks("wiremock-platform", controlPanel, builder.Configuration.GetSection("Mocks"));
    api.WithPlatformMocks(mocks);

    // The condition URLs to put in orders, as the platform mocks list them in the dashboard.
    if (builder.Configuration.GetValue("Mocks:Conditions:Enabled", true))
    {
        int conditionsPort = builder.Configuration.GetValue("Mocks:Conditions:Port", 5199);
        foreach (var (condition, url) in PlatformMocksBuilderExtensions.ConditionUrls(conditionsPort))
        {
            brunoVariables["TESTDATA_URL_CONDITION_" + condition.ToUpperInvariant()] = url;
        }
    }
}

// What the settings above started, in the control panel's details in the dashboard.
controlPanel.WithActiveSettings(new Dictionary<string, string>
{
    ["ServiceBus:Emulator"] = serviceBusEmulator,
    ["Auth:Mode"] = authMode,
    ["Acs:Mode"] = acsMode,
    ["LinkMobility:Target"] = linkMobilityTarget.Length > 0 ? linkMobilityTarget : "(stub)",
    ["LinkMobility:Interactive"] = linkMobilityInteractive.ToString(),
    ["Mocks:Enabled"] = mocksEnabled.ToString(),
    ["TestHarness:Intercept"] = interceptEnabled.ToString(),
    ["Triggers:Enabled"] = triggersEnabled.ToString(),
});

AddTests("api-tests", api, "api/Altinn.Notifications.API.slnx");
AddTests("email-tests", email, "email-service/Altinn.Notifications.Email.slnx");
AddTests("sms-tests", sms, "sms-service/Altinn.Notifications.Sms.slnx");

if (builder.ExecutionContext.IsRunMode)
{
    // Generated parameters only have a value once the app host runs.
    builder.Eventing.Subscribe<BeforeStartEvent>((_, cancellationToken) => WriteClientSecretsAsync(cancellationToken));
}

var app = builder.Build();

HashSet<string> pendingRestarts = [];
List<FileSystemWatcher> watchers =
[
    WatchSource(app.Services, "api/src", api),
    WatchSource(app.Services, "email-service/src", email),
    WatchSource(app.Services, "sms-service/src", sms),
    WatchSource(app.Services, "shared/src", api, email, sms),
];

app.Run();

foreach (var watcher in watchers)
{
    watcher.Dispose();
}

// Writes the files Bruno and k6 read the mock token issuer's credentials from. Both are git-ignored and written on every start.
async Task WriteClientSecretsAsync(CancellationToken cancellationToken)
{
    if (tokenCredentials is not null)
    {
        string password = await tokenCredentials.Password.GetValueAsync(cancellationToken) ?? string.Empty;
        brunoVariables["TOKEN_BASIC_AUTH_PW"] = password;

        // A k6 secret source for altinn_env=local: k6 run ... --secret-source=file=.secrets.aspire
        string k6 = Path.Combine(builder.AppHostDirectory, Components, "api", "test", "k6", ".secrets.aspire");
        await File.WriteAllLinesAsync(k6, ["tokenGeneratorUserName=" + tokenCredentials.Username, "tokenGeneratorUserPwd=" + password], cancellationToken);
    }

    WriteBrunoEnvironment(brunoVariables);
}

// Writes ".env.v2 aspire" in the Bruno collection: the test data in aspire.env with the values that follow from these settings.
// Bruno builds that read .env.<environment name> files use it while "v2 aspire" is selected, over every other .env file.
// It is written again on every start, so it always matches the stack that runs from this checkout.
void WriteBrunoEnvironment(Dictionary<string, string> variables)
{
    string collection = Path.Combine(builder.AppHostDirectory, Components, "api", "test", "bruno");
    Dictionary<string, string> remaining = new(variables);
    List<string> lines =
    [
        "# Written by tools/aspire/apphost.cs on every start, from aspire.env and the app host settings. Edits here are lost.",
    ];

    foreach (string line in File.ReadAllLines(Path.Combine(collection, "aspire.env")))
    {
        int separator = line.IndexOf('=');
        if (line.StartsWith('#') || separator < 1)
        {
            continue;
        }

        string key = line[..separator];
        lines.Add(remaining.Remove(key, out string? value) ? key + "=" + value : line);
    }

    lines.AddRange(remaining.Select(variable => variable.Key + "=" + variable.Value));
    File.WriteAllLines(Path.Combine(collection, ".env.v2 aspire"), lines);
}

// OpenServiceBus sends its own traces and metrics (osb.send, osb.messages.*, osb.queue.depth) over OTLP to a collector that splits
// them by queue and passes them on to the dashboard (tools/asb-emulator/otel-collector.yaml).
// The collector reaches the dashboard as host.docker.internal, but it does not trust the development certificate on the dashboard's
// https OTLP endpoint, so the dashboard also takes OTLP over plain HTTP on ServiceBus:TelemetryPort, on localhost only. Aspire refuses
// an http endpoint unless unsecured transport is allowed, which this turns on for that reason alone. That endpoint still needs the
// dashboard's OTLP API key. The key is kept for the checkout instead of made for each run, so the collector's settings stay the same
// and compose does not recreate it on every start.
(string Endpoint, string ApiKey) AddOpenServiceBusTelemetry()
{
    const string otlpHttpEndpointUrl = "ASPIRE_DASHBOARD_OTLP_HTTP_ENDPOINT_URL";
    builder.Configuration[otlpHttpEndpointUrl] ??= "http://localhost:" + builder.Configuration.GetValue("ServiceBus:TelemetryPort", 21294);
    if (builder.Configuration[otlpHttpEndpointUrl]!.StartsWith("http:", StringComparison.OrdinalIgnoreCase))
    {
        builder.Configuration["ASPIRE_ALLOW_UNSECURED_TRANSPORT"] = "true";
    }

    string endpoint = new UriBuilder(builder.Configuration[otlpHttpEndpointUrl]!) { Host = "host.docker.internal" }.Uri.ToString().TrimEnd('/');

    const string apiKeyName = "dashboard-otlp-api-key";
    string apiKey = builder.Configuration["Parameters:" + apiKeyName] ?? Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
    builder.AddParameter(apiKeyName, new KnownParameterDefault(apiKey), secret: true, persist: true);
    builder.Configuration["AppHost:OtlpApiKey"] = apiKey;

    return (endpoint, apiKey);
}

void StartContainer(string workingDirectory, string[] runtimeArgs, Dictionary<string, string>? environment = null)
{
    var startInfo = new ProcessStartInfo(containerRuntime, runtimeArgs) { WorkingDirectory = Path.Combine(builder.AppHostDirectory, workingDirectory) };
    foreach (var (key, value) in environment ?? [])
    {
        startInfo.Environment[key] = value;
    }

    Process runtime;
    try
    {
        runtime = Process.Start(startInfo)!;
    }
    catch (Win32Exception)
    {
        throw new InvalidOperationException($"{containerRuntime} is not installed. Install it, or set ContainerRuntime in appsettings.Local.json.");
    }

    using (runtime)
    {
        runtime.WaitForExit();
        if (runtime.ExitCode != 0)
        {
            throw new InvalidOperationException($"{containerRuntime} {string.Join(' ', runtimeArgs)} failed. Check that {containerRuntime} is running, or set ContainerRuntime.");
        }
    }
}

// docker first, like Aspire.
static string DetectContainerRuntime()
{
    foreach (var runtime in new[] { "docker", "podman" })
    {
        if (IsRunning(runtime))
        {
            return runtime;
        }
    }

    throw new InvalidOperationException("Neither docker nor podman is running. Start one of them, or set ContainerRuntime in appsettings.Local.json.");
}

static bool IsRunning(string runtime)
{
    using var process = new Process
    {
        StartInfo = new ProcessStartInfo(runtime, ["info"]) { RedirectStandardOutput = true, RedirectStandardError = true },
    };
    process.OutputDataReceived += (_, _) => { };
    process.ErrorDataReceived += (_, _) => { };

    try
    {
        process.Start();
    }
    catch (Win32Exception)
    {
        return false;
    }

    process.BeginOutputReadLine();
    process.BeginErrorReadLine();
    if (!process.WaitForExit(TimeSpan.FromSeconds(15)))
    {
        process.Kill();
        return false;
    }

    return process.ExitCode == 0;
}

// No launch profiles: email and sms hardcode ASPNETCORE_URLS, which collides with Aspire's.
// Fixed, unproxied ports because the services call each other on hardcoded localhost URLs.
IResourceBuilder<DotnetProjectResource> AddService(string name, string projectPath, int port, string swaggerPath, string clusterService)
{
    string swaggerUrl = $"http://localhost:{port}/{swaggerPath}";

    var service = builder.AddDotnetProject(name, projectPath, options => options.ExcludeLaunchProfile = true)
        .WithHttpEndpoint(port: port, targetPort: port, isProxied: false)
        .WithUrl(swaggerUrl, "Swagger")
        .WithEnvironment("ASPNETCORE_ENVIRONMENT", "Development");

    AddClusterSwitch(service, clusterService, port);
    return service;
}

void AddClusterSwitch(IResourceBuilder<DotnetProjectResource> service, string clusterService, int port)
{
    Process? forward = null;

    service.WithCommand(
        "use-cluster",
        "Use cluster",
        async context =>
        {
            await context.Services.GetRequiredService<ResourceCommandService>().ExecuteCommandAsync(service.Resource, KnownResourceCommands.StopCommand, context.CancellationToken);

            var logger = context.Services.GetRequiredService<ResourceLoggerService>().GetLogger(service.Resource);
            forward = StartPortForward(clusterService, port, logger);
            var started = forward;
            context.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.Register(() => started.Kill());

            await context.Services.GetRequiredService<ResourceNotificationService>().PublishUpdateAsync(service.Resource, s => s with { State = new ResourceStateSnapshot("Cluster", KnownResourceStateStyles.Info) });
            return CommandResults.Success();
        },
        new CommandOptions { IconName = "Cloud", UpdateState = _ => forward is null ? ResourceCommandState.Enabled : ResourceCommandState.Hidden });

    service.WithCommand(
        "use-local",
        "Use local",
        async context =>
        {
            forward?.Kill();
            forward = null;
            return await context.Services.GetRequiredService<ResourceCommandService>().ExecuteCommandAsync(service.Resource, KnownResourceCommands.StartCommand, context.CancellationToken);
        },
        new CommandOptions { IconName = "Desktop", UpdateState = _ => forward is null ? ResourceCommandState.Hidden : ResourceCommandState.Enabled });
}

static Process StartPortForward(string clusterService, int port, ILogger logger)
{
    var process = new Process
    {
        StartInfo = new ProcessStartInfo("kubectl", ["port-forward", $"service/{clusterService}", $"{port}:80"])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        },
        EnableRaisingEvents = true,
    };

    process.OutputDataReceived += (_, e) =>
    {
        if (e.Data is not null)
        {
            logger.LogInformation("{Line}", e.Data);
        }
    };
    process.ErrorDataReceived += (_, e) =>
    {
        if (e.Data is not null)
        {
            logger.LogError("{Line}", e.Data);
        }
    };
    process.Exited += (_, _) => logger.LogWarning("kubectl port-forward exited with code {ExitCode}", process.ExitCode);

    process.Start();
    process.BeginOutputReadLine();
    process.BeginErrorReadLine();
    return process;
}

void AddTests(string name, IResourceBuilder<DotnetProjectResource> service, string solution)
{
    var tests = builder.AddExecutable(name, "dotnet", ".", "test", $"{Components}/{solution}")
        .WithExplicitStart()
        .WithParentRelationship(service.Resource);

    builder.Eventing.Subscribe<BeforeStartEvent>(async (e, ct) =>
    {
        var notifications = e.Services.GetRequiredService<ResourceNotificationService>();
        await notifications.PublishUpdateAsync(tests.Resource, s => s with { IsHidden = true });

        var stopping = e.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
        _ = ShowTestResultAsync(notifications, tests.Resource, stopping);
    });

    service.WithCommand(
        "run-tests",
        "Run tests",
        async context =>
        {
            await context.Services.GetRequiredService<ResourceNotificationService>().PublishUpdateAsync(tests.Resource, s => s with { IsHidden = false });
            return await context.Services.GetRequiredService<ResourceCommandService>().ExecuteCommandAsync(tests.Resource, KnownResourceCommands.StartCommand, context.CancellationToken);
        },
        new CommandOptions { IconName = "Beaker", IsHighlighted = false });
}

// .sql is left out because the API build regenerates a .sql file under src on every run.
FileSystemWatcher WatchSource(IServiceProvider services, string folder, params IResourceBuilder<DotnetProjectResource>[] affected)
{
    string[] extensions = [".cs", ".csproj", ".json"];
    var watcher = new FileSystemWatcher(Path.Combine(builder.AppHostDirectory, Components, folder)) { IncludeSubdirectories = true };

    FileSystemEventHandler onChange = (_, e) =>
    {
        string separator = Path.DirectorySeparatorChar.ToString();
        if (!extensions.Contains(Path.GetExtension(e.FullPath)) || e.FullPath.Contains($"{separator}bin{separator}") || e.FullPath.Contains($"{separator}obj{separator}"))
        {
            return;
        }

        foreach (var service in affected)
        {
            _ = NotifyChangedAsync(services, service.Resource);
        }
    };

    watcher.Changed += onChange;
    watcher.Created += onChange;
    watcher.Deleted += onChange;
    watcher.Renamed += (sender, e) => onChange(sender, e);
    watcher.EnableRaisingEvents = true;
    return watcher;
}

async Task NotifyChangedAsync(IServiceProvider services, DotnetProjectResource service)
{
    lock (pendingRestarts)
    {
        if (!pendingRestarts.Add(service.Name))
        {
            return;
        }
    }

    await Task.Delay(TimeSpan.FromSeconds(2));

    var result = await services.GetRequiredService<IInteractionService>().PromptNotificationAsync(
        $"{service.Name} has changed",
        "Rebuild it to pick up the changes.",
        new NotificationInteractionOptions { Intent = MessageIntent.Warning, PrimaryButtonText = "Rebuild" });

    lock (pendingRestarts)
    {
        pendingRestarts.Remove(service.Name);
    }

    if (!result.Canceled && result.Data)
    {
        await services.GetRequiredService<ResourceCommandService>().ExecuteCommandAsync(service, KnownResourceCommands.RebuildCommand);
    }
}

async Task ShowTestResultAsync(ResourceNotificationService notifications, IResource tests, CancellationToken cancellationToken)
{
    await foreach (var update in notifications.WatchAsync(cancellationToken))
    {
        string? state = update.Snapshot.State?.Text;
        if (update.Resource != tests || update.Snapshot.ExitCode is not int exitCode || (state != KnownResourceStates.Finished && state != KnownResourceStates.Exited))
        {
            continue;
        }

        var result = exitCode == 0
            ? new ResourceStateSnapshot("Passed", KnownResourceStateStyles.Success)
            : new ResourceStateSnapshot("Failed", KnownResourceStateStyles.Error);

        await notifications.PublishUpdateAsync(tests, s => s with { State = result });
    }
}

/// <summary>
/// A default for a persisted parameter whose value the app host needs while it builds the app model, before generated parameters
/// have a value. Aspire saves it in the app host's secrets on the first run, and later runs read it from there.
/// </summary>
/// <param name="value">The value to use and save.</param>
internal sealed class KnownParameterDefault(string value) : ParameterDefault
{
    /// <inheritdoc/>
    public override string GetDefaultValue() => value;

    /// <summary>
    /// Writes a generated default, so a manifest never holds the value.
    /// </summary>
    /// <param name="context">The manifest being written.</param>
    public override void WriteToManifest(ManifestPublishingContext context) => new GenerateParameterDefault { Special = false }.WriteToManifest(context);
}
