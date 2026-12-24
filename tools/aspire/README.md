# Aspire app host

Runs the whole Notifications stack locally from one command, with logs, traces and metrics from all services in the Aspire dashboard.

For step-by-step recipes for common tasks, such as sending a test SMS, testing a failed delivery or answering a platform call yourself, see the [how-to](how-to.md).

## Prerequisites

* [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0)
* A trusted ASP.NET Core development certificate: `dotnet dev-certs https --trust`. The condition mock serves it, so the API can call the condition URLs over https.

  On Linux, `aspire run` takes care of the certificate itself, so you need neither the command nor `SSL_CERT_DIR`. It creates the development certificate if there is none, adds it to .NET's trusted root store (`~/.dotnet/corefx/cryptography/x509stores/root`), and starts each resource with an `SSL_CERT_DIR` that includes it. If you do run `dotnet dev-certs https --trust`, it exits with code 4 and warns that `SSL_CERT_DIR` must include `$HOME/.aspnet/dev-certs/trust`. That only matters for tools outside .NET that use OpenSSL, and the stack works without it. Tested on Ubuntu 26.04 with the .NET 11 SDK and Aspire CLI 17.
* [Aspire CLI](https://aspire.dev/get-started/install-cli/) 17 or later. The app host gets the dashboard and the orchestrator from the CLI, so an older CLI cannot run it. Update with `aspire update --self`.
* Docker or [Podman](https://podman.io/). The app host uses whichever is running (see [Settings](#settings))
* A container named `notifications-db` with the database and roles from [Database Setup](../../getting-started.md#3-database-setup-postgresql), or a local PostgreSQL (see [Settings](#settings)). For example (replace `podman` with `docker` if you use Docker):

  ```bash
  podman run -d --name notifications-db -p 127.0.0.1:5432:5432 \
    -e POSTGRES_USER=platform_notifications_admin \
    -e POSTGRES_PASSWORD=Password \
    -e POSTGRES_DB=notificationsdb \
    -v notifications-db-data:/var/lib/postgresql \
    docker.io/library/postgres:17.11-alpine

  podman exec notifications-db psql -U platform_notifications_admin -d notificationsdb -c "CREATE ROLE platform_notifications WITH LOGIN PASSWORD 'Password';"
  ```

* `kubectl`, logged in to a cluster, only if you want to use [Use cluster](#use-cluster--use-local).

## Run

```bash
cd tools/aspire
aspire run
```

The dashboard opens on `https://localhost:17193` and needs a trusted .NET development certificate (`aspire certs trust`). To skip the certificate, run it over plain HTTP with the `http` profile from `apphost.run.json`:

```bash
aspire run -lp http
```

The dashboard is then on `http://localhost:15193` with no login token. The services already use plain HTTP, so only the dashboard changes. It shows an "Endpoint is unsecured" banner, which is expected: anything on the machine can send telemetry to it or read it, so use the profile on your own machine only.

## Settings

Override `appsettings.json` in a git-ignored `appsettings.Local.json`.

| Setting | Default | Description |
| :--- | :--- | :--- |
| `ContainerRuntime` | (none) | `docker` or `podman`, used to start the containers and tail their logs. Without it, `ASPIRE_CONTAINER_RUNTIME` is used if set, or else the first of `docker` and `podman` that is running |
| `Postgres:UseContainer` | `true` | `false` uses a local PostgreSQL instead of starting a container |
| `Postgres:ContainerName` | `notifications-db` | The Postgres container to start |
| `Postgres:Port` | `5432` | Points the API at another port, e.g. to keep a separate database next to the one you use for development |
| `ServiceBus:Emulator` | `microsoft` | `microsoft` or `openservicebus`, see [Service Bus emulator](#service-bus-emulator) |
| `ServiceBus:AmqpPort` | `5672` | Host port for AMQP. Another port gives the services and `mock-acs` a connection string with that port, e.g. to run one emulator next to the other |
| `ServiceBus:HealthPort` | `5300` | Host port for the emulator's health endpoint. Change it if 5300 is taken, e.g. by Altinn localtest. |
| `ServiceBus:ExplorerPort` | `5400` | Host port for the OpenServiceBus Explorer UI. Only used with `openservicebus`. |
| `ServiceBus:OpenServiceBusImage` | `mauritsarissen/openservicebus:1.12.1` | The OpenServiceBus image, e.g. a local build with [telemetry](#openservicebus-telemetry). Only used with `openservicebus`. |
| `ServiceBus:TelemetryPort` | `21294` | The dashboard's extra OTLP/HTTP port on localhost, where OpenServiceBus sends its [telemetry](#openservicebus-telemetry). Only used with `openservicebus`. |
| `Auth:Mode` | `mock` | `mock` or `at23`, see [Authentication](#authentication) |
| `Auth:Port` | `5094` | Port of the `mock-auth` resource |
| `Acs:Mode` | `mock` | `mock` or `real`, see [Email through the ACS mock](#email-through-the-acs-mock) |
| `Acs:Port` | `5095` | Port of the `mock-acs` resource |
| `Mocks:Enabled` | `true` | `false` turns all [platform mocks](#platform-mocks) off |
| `Mocks:<System>:Enabled` | `true` | Turns one mock off: `Profile`, `Register`, `Authorization`, `Dialogporten`, `Conditions` or `Maskinporten` |
| `Mocks:<System>:Port` | `5131`, `5121`, `5151`, `5171`, `5199`, `5197` | Port of each mock |
| `TestHarness:Intercept` | `false` | `true` sends what the mocks do not recognise to the [control panel](#test-harness-control-panel) |
| `TestHarness:Port` | `5096` | Port of the `testharness-controlpanel` resource |
| `TestHarness:TimeoutSeconds` | `120` | How long the control panel holds an intercepted request before it answers 504 |
| `Triggers:Enabled` | `true` | Calls the API's trigger endpoints on an interval, like the cron jobs in the cluster. `false` starts every job paused. See [Triggers](#triggers). |
| `Triggers:Jobs:<name>:Enabled` | see [Triggers](#triggers) | Whether one trigger runs on its own, e.g. `Triggers:Jobs:sendemail:Enabled` |
| `Triggers:Jobs:<name>:IntervalSeconds` | see [Triggers](#triggers) | Seconds between runs of one trigger |
| `Triggers:Jobs:<name>:Hours` | see [Triggers](#triggers) | The UTC hours one trigger runs in, like a cron hour field (`7-16`). Empty is all day. |
| `LinkMobility:Port` | `5093` | Port of the `wiremock-linkmobility` resource |
| `LinkMobility:Target` | empty | Sends SMS through LinkMobility, see [SMS through the LinkMobility proxy](#sms-through-the-linkmobility-proxy) |
| `LinkMobility:Interactive` | `false` | `true` holds every SMS send in the [control panel](#test-harness-control-panel). Needs `TestHarness:Intercept`. |
| `LinkMobility:DeliveryReportDelaySeconds` | `2` | Delay between an accepted SMS and its delivery report |

For example, a separate database on 5442 and localtest running:

```json
{
  "Postgres": {
    "ContainerName": "notifications-aspire-db",
    "Port": 5442
  },
  "ServiceBus": {
    "HealthPort": 5301
  }
}
```

Aspire builds the API, Email and SMS projects in one coordinated build before it starts them, so their builds of the shared project do not collide.

## What it starts

| Resource | What it is | Port |
| :--- | :--- | :--- |
| `api` | `components/api/src/Altinn.Notifications` | 5090 |
| `email` | `components/email-service/src/Altinn.Notifications.Email` | 5091 |
| `sms` | `components/sms-service/src/Altinn.Notifications.Sms` | 5092 |
| `wiremock-linkmobility` | The [LinkMobility proxy](../src/Altinn.Notifications.Tools.LinkMobilityProxy/README.md), which `sms` sends to instead of LinkMobility | 5093 |
| `mock-auth` | The [mock token issuer](../src/Altinn.Notifications.Tools.MockAuth/README.md) the API trusts. Not started when `Auth:Mode` is `at23`. | 5094 |
| `mock-acs` | The [ACS mock](../src/Altinn.Notifications.Tools.AcsMock/README.md) that `email` sends to instead of Azure Communication Services. Not started when `Acs:Mode` is `real`. | 5095 |
| `wiremock-platform` | The [platform mocks](#platform-mocks) for Profile, Register, Authorization, Dialogporten, Maskinporten and condition endpoints. Not started when `Mocks:Enabled` is `false`. | 5131, 5121, 5151, 5171, 5199, 5197 |
| `testharness-controlpanel` | The [test harness control panel](#test-harness-control-panel). Always started. Calls the [trigger endpoints](#triggers) on a schedule, and the mocks are grouped under it in the dashboard. | 5096 |
| `postgres` | Starts the `notifications-db` container and shows its logs | 5432 |
| `servicebus` | Starts the [Service Bus emulator](#service-bus-emulator) from `tools/asb-emulator` and shows its logs | 5672 |
| `altinn.notifications.email.send`, `altinn.notifications.sms.send`, ... | One per queue in `tools/asb-emulator/config.json`, under `servicebus`. See [Queues](#queues). | |
| `servicebus-otel` | Shows the logs of the collector that passes OpenServiceBus's telemetry to the dashboard. Only with `ServiceBus:Emulator` = `openservicebus`. See [OpenServiceBus telemetry](#openservicebus-telemetry). | |

* The services run with `ASPNETCORE_ENVIRONMENT=Development` on fixed ports, so the URLs in `appsettings*.json` keep working.
* Each service has a **Swagger** link in the URLs column.
* The services wait until `postgres` is running and the emulator reports healthy.
* The containers live in Podman or Docker, not in Aspire. Stopping Aspire stops the services, but `notifications-db` and the emulator keep running.

## Service Bus emulator

`ServiceBus:Emulator` picks the emulator. Both read the queues from `tools/asb-emulator/config.json`.

| | `microsoft` (default) | `openservicebus` |
| :--- | :--- | :--- |
| What | [Microsoft's emulator](https://learn.microsoft.com/azure/service-bus-messaging/overview-emulator) and a SQL Server container, from `docker-compose.yaml` | [OpenServiceBus](https://github.com/mauritsarissen/OpenServiceBus) 1.12.1, one container from `docker-compose.openservicebus.yaml`, MIT-licensed, one maintainer |
| Containers | `servicebus-emulator`, `mssql` | `openservicebus` |
| Ports | AMQP 5672, HTTP 5300 (health and administration client) | AMQP and administration client on 5672, REST API and health on 5300, Explorer UI on 5400 |
| Queues after a restart | Empty and `Active` | Empty and `Active` (in-memory storage) |
| UI | None | **Explorer** link on `servicebus`: queues with counts, status, send, receive, dead-letter, purge, and charts of the counts while the page is open |
| Message counts | Always 0 | Active, dead-lettered and scheduled, as in Azure |
| Suspended queues | Behave as in Azure | Differ from Azure, see [Set queue status](#set-queue-status) |

To try OpenServiceBus next to a running Microsoft emulator, move its ports:

```json
{
  "ServiceBus": {
    "Emulator": "openservicebus",
    "AmqpPort": 5682,
    "HealthPort": 5310
  }
}
```

### OpenServiceBus telemetry

OpenServiceBus records its own traces and metrics, and the app host points the container at the dashboard. The 1.12.1 image has no exporter, so nothing arrives from it, and the queue resources show the message counts instead. An image with OTLP export (not released yet, see [mauritsarissen/OpenServiceBus](https://github.com/mauritsarissen/OpenServiceBus)) sends them as `servicebus`, with the queue in `messaging.destination.name`:

* Traces: `osb.send`, `osb.receive` and `osb.settle` for every message. Each is a trace of its own: OpenServiceBus does not continue the sender's trace.
* Metrics: `osb.messages.sent`, `.received`, `.dispositioned`, `.deadlettered` and `.expired`, and `osb.queue.depth` per queue, every 5 seconds. A counter shows up once it has counted something.

They go through an OpenTelemetry Collector, `openservicebus-otel` from the same compose file, whose logs are the resource `servicebus-otel`. It splits them by queue ([otel-collector.yaml](../asb-emulator/otel-collector.yaml)):

* Each queue's metrics and traces show on that queue's own Metrics and Traces pages, e.g. `altinn.notifications.sms.send`. Its dead-letter queues count as the queue, with `$DeadLetterQueue` or `$Transfer/$DeadLetterQueue` in the `subqueue` dimension.
* `servicebus` keeps the metrics for all queues together, with the queue as a dimension. Its traces are only on the queues' pages, and under All resources.

To use a local build of it:

```json
{
  "ServiceBus": {
    "Emulator": "openservicebus",
    "OpenServiceBusImage": "openservicebus:otlp-dev"
  }
}
```

How it reaches the dashboard:

* The collector reaches the dashboard as `host.docker.internal`, but it does not trust the development certificate on the dashboard's https OTLP endpoint. So with `openservicebus` the dashboard also takes OTLP over plain HTTP on `localhost:21294` (`ServiceBus:TelemetryPort`), and the app host sets `ASPIRE_ALLOW_UNSECURED_TRANSPORT`, without which Aspire refuses an http endpoint. The dashboard and its other endpoints stay on https.
* That endpoint needs the dashboard's OTLP API key like the other one. The app host keeps the key for the checkout, in the parameter `dashboard-otlp-api-key` (`aspire secret list`), instead of making a new one on each run. The collector's settings then stay the same, so compose does not recreate it on every start.
* Changing the image recreates the OpenServiceBus container, and empties its queues, on the next start.

## Authentication

By default (`Auth:Mode` = `mock`) the API trusts tokens from the local `mock-auth` resource instead of at23, so you need no at23 account or token generator credentials. To get a token in Bruno, select the `v2 aspire` environment and run `test-util/new auth token`. The other requests then use it. Or fetch one yourself, from `tools/aspire`, with the [generated password](#generated-credentials):

```bash
curl -u "mock:$(aspire secret get Parameters:mock-auth-password)" "http://localhost:5094/api/GetEnterpriseToken?org=ttd&scopes=altinn:serviceowner/notifications.create"
```

The issuer also makes the tokens for composed email, the support dashboard and the end user notification log, and the `dashboard` and `enduser` folders in Bruno fetch theirs from it. See [tokens the API accepts](../src/Altinn.Notifications.Tools.MockAuth/README.md#tokens-the-api-accepts).

Set `Auth:Mode` to `at23` to keep the API's own settings and use tokens from the Altinn test token generator, e.g. with the `v2 local` environment in Bruno.

## Generated credentials

The mocks and the services share three secrets. The app host generates them the first time it runs from a checkout and keeps them in its Aspire secrets, so they stay the same between runs and nothing is committed:

| Parameter | Used by |
| :--- | :--- |
| `mock-auth-password` | `mock-auth`'s basic auth, with the user `mock`. Bruno, k6 and the **Send test SMS** and **Send test email** commands get it from the app host. |
| `mock-acs-access-key` | `mock-acs`, and the `accesskey` in `email`'s connection string |
| `wiremock-linkmobility-delivery-report-password` | `wiremock-linkmobility`'s delivery reports to `sms`, with the user `linkmobility-mock` |

* They show as parameters under their mock in the dashboard.
* From `tools/aspire`, `aspire secret list` shows them and `aspire secret get Parameters:<name>` prints one.
* Delete one with `aspire secret delete Parameters:<name>`, and the next run generates a new one.
* The secrets belong to the app host's path, so another checkout or worktree gets its own.
* On every start the app host writes the token issuer's credentials for [Bruno](#bruno) (`.env.v2 aspire`) and [k6](#k6) (`.secrets.aspire`). Both files are ignored by git.

## Email through the ACS mock

By default (`Acs:Mode` = `mock`) `email` sends to the local `mock-acs` resource instead of Azure Communication Services, so no ACS connection string is needed and nothing leaves the machine. The app host gives `email` a connection string with the [generated](#generated-credentials) `mock-acs-access-key`, and the mock rejects requests that are not signed with it.

The mock answers the send and the status polls, and then puts a delivery report on the emulator's `altinn.notifications.email.deliveryreports` queue, so an email ends as `Email_Delivered` like in Azure. The recipient address picks other outcomes, e.g. `bounce@example.com` ends as `Email_Failed_Bounced`. See the [scenarios](../src/Altinn.Notifications.Tools.AcsMock/README.md#scenarios).

To try it, fetch a token and send an instant email:

```bash
TOKEN=$(curl -s -u "mock:$(aspire secret get Parameters:mock-auth-password)" "http://localhost:5094/api/GetEnterpriseToken?org=ttd&scopes=altinn:serviceowner/notifications.create")
curl -X POST http://localhost:5090/notifications/api/v1/future/orders/instant/email   -H "Authorization: Bearer $TOKEN" -H "Content-Type: application/json"   -d '{"idempotencyId":"acs-1","sendersReference":"acs-test","recipientEmail":{"emailAddress":"ola.nordmann@example.com","emailSettings":{"subject":"Test","body":"Test","contentType":"Plain","senderEmailAddress":"noreply@altinn.no"}}}'
```

The `mock-acs` log shows each request and response with recipient addresses, subjects and bodies masked, and each delivery report it sends.

Set `Acs:Mode` to `real` to keep the email service's own `CommunicationServicesSettings:ConnectionString`, e.g. from its user secrets. **Use cluster** on `email` bypasses the mock, since the cluster's email service uses its own ACS.

With `TestHarness:Intercept`, requests the mock does not recognise go to the [control panel](#test-harness-control-panel) on port 5096 instead of getting a 404.

## Platform mocks

The API looks up contact points in Profile, names in Register and access in Authorization, asks Dialogporten whether an end user may see a dialog's notification log, and calls the condition endpoint of an order before sending, with a token from Maskinporten. By default the `wiremock-platform` resource answers all of these locally, so orders to persons and organisations, with conditions and reminders, are processed without at23. See the [tool's README](../src/Altinn.Notifications.Tools.PlatformMocks/README.md) for what each mock answers.

| System | Port | What the app host sets on the API |
| :--- | :--- | :--- |
| Profile | 5131 | `PlatformSettings:ApiProfileEndpoint` |
| Register | 5121 | `PlatformSettings:ApiRegisterEndpoint` |
| Authorization | 5151 | `PlatformSettings:ApiAuthorizationEndpoint` |
| Dialogporten | 5171 | `DialogportenSettings:BaseUrl` |
| Conditions | 5199 | Nothing. Orders point to the condition URLs themselves, which are listed in the URLs column. They use `https://conditions.dev.localhost`, since the API does not accept `localhost` in condition URLs. .NET resolves it to loopback, and the development certificate covers it. |
| Maskinporten | 5197 | `SendConditionClient:MaskinportenSettings:TokenEndpoint`, `AssertionAudience`, `ClientId`, and an `EncodedJwk` made for each run |

* Any national identity number or organisation number gets contact points, so k6 can use random ones.
* A system that is turned off keeps the endpoint from the API's own `appsettings.json`, for example `localhost:5030` for a local altinn-profile.
* The Maskinporten settings use the configurable endpoints in `Altinn.ApiClients.Maskinporten` 10.2.0 and later ([Altinn/altinn-apiclient-maskinporten#92](https://github.com/Altinn/altinn-apiclient-maskinporten/pull/92)).
* With `TestHarness:Intercept`, requests a mock does not recognise go to the [control panel](#test-harness-control-panel) on 5096 instead of a 404.

To run Bruno and k6 against the mocks, see [Bruno and k6](#bruno-and-k6).

The `testharness-controlpanel` resource calls the trigger endpoints, so a future order is sent within about 15 seconds of its send time. See [Triggers](#triggers).

## Test harness control panel

The `testharness-controlpanel` resource on 5096 always starts, and the mocks (`mock-auth`, `mock-acs`, `wiremock-linkmobility` and `wiremock-platform`) are its children in the dashboard, so they fold together under it. See the [tool's README](../src/Altinn.Notifications.Tools.TestHarness/README.md).

With `TestHarness:Intercept` set to `true`, the `mock-acs`, `wiremock-linkmobility` and `wiremock-platform` resources send requests they have no mapping for to it, instead of answering 404. They wait for it to start. The control panel holds each request until you answer it in its GUI, or until `TestHarness:TimeoutSeconds`, when it answers 504 with `X-Simulator: timeout`.

```json
{
  "TestHarness": { "Intercept": true }
}
```

* The **Control panel** link in the URLs column opens the GUI.
* The **Phone** link opens its [Phone tab](../src/Altinn.Notifications.Tools.TestHarness/README.md#phone), where every SMS `wiremock-linkmobility` receives shows up as on the recipient's phone, with its delivery status. The app host sets `LinkMobilityProxySettings__MirrorUrl` so the mock sends copies there. They are unmasked, since it is local test data and the control panel only listens on localhost; the mock's own log stays masked.
* The **Inbox** link opens its [Inbox tab](../src/Altinn.Notifications.Tools.TestHarness/README.md#inbox), the same for every email `mock-acs` receives, with the HTML body in a sandbox without scripts. The app host sets `AcsMockSettings__MirrorUrl` for it.
* Each held request links to its trace in the dashboard when it has a `traceparent`.
* While a request is held, the dashboard shows a notification with an **Answer it** link to the GUI. It goes away when the request is answered, times out or is cancelled. Answering stays in the GUI.
* The mapped endpoints are still answered by the mocks. To try it, call a mock on a path it does not know, e.g. `curl -i http://localhost:5131/profile/api/v1/unknown`, and answer it in the GUI.
* Per system, **Auto-reply** answers at once with a template, e.g. to make every unknown Profile call a 500 while k6 runs.
* With `LinkMobility:Interactive` also `true`, every SMS send is held in the control panel, not only unknown requests. See [SMS through the LinkMobility proxy](#sms-through-the-linkmobility-proxy).

The control panel used to be called the simulator. Its settings moved, and the app host stops with an error if it finds the old `Simulator` section:

| Before | Now |
| :--- | :--- |
| `Simulator:Enabled` | `TestHarness:Intercept`. The control panel itself always starts now. |
| `Simulator:Port` | `TestHarness:Port` |
| `Simulator:TimeoutSeconds` | `TestHarness:TimeoutSeconds` |

## Triggers

In the cluster, cron jobs call the API's `/notifications/api/v1/trigger/...` endpoints to send waiting notifications, expire old ones and clean up. Locally the `testharness-controlpanel` resource does the same, so an order that is not `instant` goes out without anyone calling a trigger by hand. Past-due orders and retries need no trigger: the API's own background service picks them up.

| Trigger | Locally | In the cluster |
| :--- | :--- | :--- |
| `sendemail` | every 15 s | `*/1 * * * *` |
| `sendemaildaytime` | every 15 s | not in the documented cron jobs |
| `sendsmsanytime` | every 15 s | `*/1 * * * *` |
| `sendsms` (daytime) | every 15 s, hours `7-16` UTC | `* 7-16 * * *` |
| `terminateexpirednotifications` | every 60 s | `*/15 * * * *` |
| `deleteoldstatusfeedrecords` | off, every 300 s, hours `2-5` UTC | `*/5 2-5 * * *` |
| `pastdueoneorder`, `retryoneorder` | off, run by hand | not scheduled, debug only |

The cluster schedules are from [docs/architecture/notifications.md](../../docs/architecture/notifications.md#cron-jobs). The intervals are shorter locally so a test order goes out quickly.

* The daytime triggers run as in the cluster: the scheduler calls them within their cron hours, and the API itself skips the work outside its send window (09-17 Norwegian time, `NotificationConfig:SmsSendWindowStartHour` and the like). A daytime order made in the evening waits until the next morning, as in production.
* The trigger endpoints have no authentication: in the cluster only the cron jobs inside it reach them. The scheduler sends an empty `POST` with `Content-Type: application/json`, which the endpoints require.
* A job never overlaps itself, like `concurrencyPolicy: Forbid` in the cluster. A run that is due while the previous one is still going is skipped.
* The **Triggers** link in the URLs column opens the control panel's **Triggers** tab. Each trigger can be paused or resumed, have its interval and hours changed, or be run now. It shows the last run (time, status, duration, response) and the last 20 runs. Changes last until the control panel restarts. For lasting ones, set `Triggers:Jobs` in `appsettings.Local.json`:

```json
{
  "Triggers": {
    "Jobs": {
      "sendemail": { "IntervalSeconds": 5 },
      "terminateexpirednotifications": { "Enabled": false }
    }
  }
}
```

* The first trigger calls can fail while the API starts. With `TestHarness:Intercept` off, the `testharness-controlpanel` resource waits for the API's process, but not until the API listens. With it on, it cannot wait at all, since the mocks wait for the control panel and the API for the mocks. The Triggers tab shows those calls as `no response`, and the log says once when a trigger fails and once when it works again.
* With `Triggers:Enabled` set to `false` the control panel still starts, with every trigger paused. Run them from the **Triggers** tab, or call `POST http://localhost:5090/notifications/api/v1/trigger/sendsmsanytime`, `sendsms` or `sendemail` yourself to send what is waiting.

## SMS through the LinkMobility proxy

`sms` sends to the `wiremock-linkmobility` resource instead of LinkMobility. It logs every request and response with the password, recipient numbers and message texts masked. Filter the structured logs on `wiremock-linkmobility`, or open the trace of an SMS to see the call next to the SMS service's span.

By default it is a stub, so nothing leaves the machine and no credentials are needed. It answers the send and then posts a delivery report to `sms`, so an SMS ends as `SMS_Delivered` like with LinkMobility. The app host gives `wiremock-linkmobility` and `sms` the same test credentials for the report endpoint. The last two digits of the recipient number pick other outcomes, e.g. `+4799999901` ends as `SMS_Failed_Undelivered`, `02` as `SMS_Failed_Expired`, `03` gets no report and `04` is rejected as an invalid recipient. See the [scenarios](../src/Altinn.Notifications.Tools.LinkMobilityProxy/README.md#scenarios).

To try it, fetch a token, order an SMS and, once the API has processed the order and the SMS shows as `SMS_New` under `GET /notifications/api/v1/future/shipment/{shipmentId}`, send what is waiting:

```bash
TOKEN=$(curl -s -u "mock:$(aspire secret get Parameters:mock-auth-password)" "http://localhost:5094/api/GetEnterpriseToken?org=ttd&scopes=altinn:serviceowner/notifications.create")
curl -X POST http://localhost:5090/notifications/api/v1/future/orders -H "Authorization: Bearer $TOKEN" -H "Content-Type: application/json" -d '{"idempotencyId":"sms-1","sendersReference":"sms-test","recipient":{"recipientSms":{"phoneNumber":"+4799999901","smsSettings":{"body":"Test","sendingTimePolicy":"Anytime"}}}}'
curl -X POST http://localhost:5090/notifications/api/v1/trigger/sendsmsanytime
```

A few seconds later the order's status is `SMS_Failed_Undelivered`. With `"sendingTimePolicy":"Daytime"`, call `trigger/sendsms` instead, which only sends during the day.

With `TestHarness:Intercept`, requests the stub does not recognise go to the [control panel](#test-harness-control-panel). Set `LinkMobility:Interactive` too to answer every send there yourself, e.g. with `LOGON FAIL` or `Invalid RCV`. `sms` then waits for the gateway until `TestHarness:TimeoutSeconds` has passed instead of 30 seconds. An answer with `STATUS OK` and a `REF` still gets a delivery report, with the state from the recipient's scenario.

```json
{
  "TestHarness": { "Intercept": true },
  "LinkMobility": { "Interactive": true }
}
```

To send real SMS through LinkMobility's test gateway, set the target in `appsettings.Local.json` and add the gateway credentials to the SMS service's user secrets, as described in the [proxy README](../src/Altinn.Notifications.Tools.LinkMobilityProxy/README.md#settings). LinkMobility then sends the delivery reports to the endpoint registered for the account, not to your machine.

```json
{
  "LinkMobility": {
    "Target": "https://xml-test.pswin.com"
  }
}
```

**Use cluster** on `sms` bypasses the proxy, since the cluster's SMS service uses its own gateway settings.

## Bruno and k6

Both run against the stack with the default `Auth:Mode` = `mock` (the `mock-auth` resource) and the platform mocks (`wiremock-platform`) on. No at23 account or token generator credentials are needed: the app host writes the [generated](#generated-credentials) password for `mock-auth` where Bruno and k6 read it.

### Bruno

`components/api/test/bruno/aspire.env` has test data that matches the platform mocks.

On every start the app host also writes `.env.v2 aspire` next to it: the values from `aspire.env`, the condition URLs on the configured `Mocks:Conditions:Port` and, with `Auth:Mode` = `mock`, `TOKEN_GENERATOR_URL`, `TOKEN_BASIC_AUTH_USER` and `TOKEN_BASIC_AUTH_PW` for `mock-auth`. It is ignored by git and overwritten on the next start, so change `aspire.env` or the app host settings instead.

* **Bruno app with environment specific .env files** (`.env.<environment name>`): open the collection in the checkout the app host runs from and select the `v2 aspire` environment. Bruno takes the `process.env` values from `.env.v2 aspire` over your own `.env`, so nothing needs copying. Run `test-util/new auth token`, and the other requests then use the token.
* **Bruno app** (`Bruno.exe`) without them: copy `.env.v2 aspire` to `.env` in the collection folder after the app host has started, open the collection, select the `v2 aspire` environment and run `test-util/new auth token`. The other requests then use the token. Copy it again if you delete `mock-auth-password`.
* **Bruno CLI in Docker**: mount the collection read-only, or the CLI writes the token into `environments/v2 aspire.bru`, and point it at the host:

  ```bash
  docker run --rm -v "<repo>/components/api/test/bruno:/bruno:ro" --env-file "<repo>/components/api/test/bruno/.env.v2 aspire"     usebruno/cli:latest run "test-util/new-auth-token.bru" "instant-demo" "v2 (future)" -r     --env "v2 aspire" --env-var host=http://host.docker.internal:5090 --env-var token_generator_url=http://host.docker.internal:5094
  ```

  The CLI warns that it cannot save the token to the read-only environment file. That is expected: it keeps the token for the rest of the run.

* **Bruno CLI** (`npm install --global @usebruno/cli`), for example on Linux: copy `.env.v2 aspire` to `.env` in the collection folder after the app host has started, and run from there:

  ```bash
  bru run "test-util/new-auth-token.bru" "instant-demo" "v2 (future)" -r --env "v2 aspire"
  ```

  It saves the token in `environments/v2 aspire.bru`, so leave that change out of your commits.

The condition URLs in `aspire.env` stay on `conditions.dev.localhost` also when Bruno runs in Docker, since the API calls them.

Instant SMS and email, future orders to phone numbers, email addresses, persons and organisations, orders with conditions and reminders, and the shipment and status feed lookups all pass. These do not:

* `composed-email`: `new auth token` only asks for `altinn:serviceowner/notifications.create`, not the `notifications.composedemail.create` scope, so they get `403` in every environment. The happy paths also need SAS URLs to real blobs.
* `notification-log`: need `dialogporten_dialog_id` and `dialogporten_transmission_id`, which no environment sets.
* `validation-demo-contract`: its `ValidationError` test compares the JSON body with a string, so it fails in every environment.

### k6

On every start the app host writes `.secrets.aspire` in `components/api/test/k6`, a k6 secret source with `mock-auth`'s user and generated password. Run the tests with `-e altinn_env=local --secret-source=file=.secrets.aspire`, see [Running against the local Aspire stack](../../components/api/test/k6/ReadMe.md#running-against-the-local-aspire-stack) in the k6 README.

## Dashboard actions

### Control panel commands

The `testharness-controlpanel` resource has these actions, so the common steps need no trip to its GUI:

| Action | What it does |
| :--- | :--- |
| **Run trigger** | Asks which trigger, calls it now whether its job is paused or not, and shows the run as the response |
| **Pause triggers** / **Resume triggers** | Pauses or resumes every trigger job, like **Pause all** and **Resume all** in the Triggers tab. Resume also turns on the jobs that are off by default. |
| **Clear Phone** / **Clear Inbox** | Empties the Phone or Inbox tab |
| **Send test SMS** / **Send test email** | Asks for a recipient and text, gets a `ttd` token from `mock-auth` and orders an instant SMS or email from `api`. It goes through `sms` or `email` to the mock and shows up in the Phone or Inbox tab. The recipient picks the mock's scenario, e.g. `+4799999901` or `bounce@example.com`. Only with `Auth:Mode` = `mock`. |

The control panel's details also list the settings that decide what the app host started: `Auth:Mode`, `Acs:Mode`, `LinkMobility:Target`, `LinkMobility:Interactive`, `Mocks:Enabled`, `TestHarness:Intercept` and `Triggers:Enabled`. Change them in `appsettings.Local.json` and restart the app host; they are not parameters, because they decide which resources exist.

### Run tests

Each service has a **Run tests** action. It runs `dotnet test` on that component's solution, e.g. `components/api/Altinn.Notifications.API.slnx`.

* The test resource is hidden until its first run. After that it shows up under the service with its own log.
* The state shows **Passed** (green) or **Failed** (red) based on the exit code.
* The API's integration tests use the same `notificationsdb` as the running `api`. Stop `api` before running `api-tests`, or the API's background jobs can change test data while the tests run.
* The `*IntegrationTestsASB` projects use Testcontainers, which needs access to Podman (for example `DOCKER_HOST` pointing to the Podman socket).

### Change alert

When a `.cs`, `.csproj` or `.json` file changes under a service's `src` folder, the dashboard shows a yellow notification with a **Rebuild** button. A change under `components/shared/src` alerts for all three services.

Use **Rebuild**, not **Restart**, to pick up a change. **Restart** starts the service again from the output it already built.

`.sql` files are ignored, because the API build regenerates one on every run. Rebuild `api` yourself after changing migration scripts.

### Use cluster / Use local

**Use cluster** stops the local service and runs `kubectl port-forward` against the same port instead, so `localhost:<port>` reaches the service in your current kube context. The state changes to **Cluster** and the kubectl output goes to the service's log. **Use local** stops the forward and starts the local service again.

| Resource | Cluster service |
| :--- | :--- |
| `api` | `service/altinn-notifications` (5090 → 80) |
| `email` | `service/altinn-notifications-email` (5091 → 80) |
| `sms` | `service/altinn-notifications-sms` (5092 → 80) |

* It uses whatever `kubectl config current-context` and namespace you are on.
* A port-forward only carries HTTP. Service Bus messages still go to the local emulator, so a forwarded service does not see messages from your local services, and the other way round.
* Use **Use local** to switch back. The normal **Start** or **Restart** fails while the forward holds the port.

### Queues

Each queue in `tools/asb-emulator/config.json` is a resource under `servicebus`, named after the queue, e.g. `altinn.notifications.sms.send`. It works with both emulators.

Aspire allows only letters, digits and hyphens in resource names, so the queue resources turn that check off to keep the dots. The dashboard shows telemetry on a resource's pages when its `service.name` is the resource name, so telemetry sent with a queue's name as `service.name` shows on that queue's Metrics and Traces pages. That is how OpenServiceBus's own telemetry gets there, see [OpenServiceBus telemetry](#openservicebus-telemetry).

* **State** shows the queue's status and the messages in it, e.g. `Receive disabled · 12 waiting · 1 dead lettered` (the dashboard turns `ReceiveDisabled · 12 waiting · 1 dead-lettered` into words). Green is `Active`, yellow `ReceiveDisabled` or `SendDisabled`, red `Disabled`, and `Unknown` means the emulator did not answer.
* The properties show the active, dead-lettered and scheduled message counts. Only OpenServiceBus reports them: the Microsoft emulator answers 0 for every count, also while messages wait.
* The queues are read every 5 seconds once `servicebus` is healthy.
* The commands **Set Active**, **Disable receive**, **Disable send** and **Disable** set the status. They are enabled while `servicebus` is healthy, except the one for the status the queue already has. From the terminal: `aspire resource altinn.notifications.sms.send disable-receive`.

### Set queue status

`servicebus` has a **Set queue status** command that [suspends a queue](https://learn.microsoft.com/azure/service-bus-messaging/entity-suspend), to see how the services handle it. Pick a queue from `tools/asb-emulator/config.json` and a status:

| Status | Send | Receive |
| :--- | :--- | :--- |
| `Active` | ✓ | ✓ |
| `ReceiveDisabled` | ✓ | `MessagingEntityDisabled` |
| `SendDisabled` | `MessagingEntityDisabled` | ✓ |
| `Disabled` | `MessagingEntityDisabled` | `MessagingEntityDisabled` |

* With the Microsoft emulator, listeners that are already connected start failing right away, and pick up the waiting messages as soon as the queue is `Active` again.
* OpenServiceBus 1.12.1 does not do the same, so use the Microsoft emulator to test suspended queues:
  * It sends connected listeners no error, so the services log no `MessagingEntityDisabled`. New receivers do get it.
  * It counts every refused delivery to a connected listener as a delivery attempt. The services' listeners try every 3 seconds in Development, so after about 30 seconds a waiting message reaches `MaxDeliveryCount` (10) and goes to the dead-letter queue instead of to the service.
  * A receive that was already waiting when the queue was disabled can still get one message.
* The emulator resets every queue to `Active` when it restarts.
* From the terminal, in `tools/aspire`:

  ```bash
  aspire resource servicebus set-queue-status --queue altinn.notifications.sms.send --status ReceiveDisabled
  ```

## Hosting extensions

The mocks are wired up by the extensions in [Altinn.Notifications.Aspire.Hosting](../src/Altinn.Notifications.Aspire.Hosting/README.md), e.g. `builder.AddAcsMock(...)` and `email.WithAcsMock(acs)`, so `apphost.cs` only reads the settings and connects the resources. The app host references the library with `#:project`. Aspire compiles against it and does not start it, since only `AddDotnetProject` makes a project a resource.

The Aspire packages in `Directory.Packages.props` (`Aspire.Hosting`, `Aspire.Hosting.AppHost` and `Aspire.Hosting.Dotnet`) have to be at the same version, and the `#:package` directives in `apphost.cs` take theirs from there. A test in the tools tests fails when they differ, so bump them together.

### Why not WireMock.Net.Aspire or Mailpit

Both come up as ready-made alternatives to the mocks here. Neither is used, for these reasons:

* **WireMock.Net.Aspire** is a separate package from the WireMock.Net project, not part of Aspire. `AddWireMock` runs WireMock.Net as a container, set up with JSON mappings or through its admin API. `wiremock-platform` already uses WireMock.Net, but in its own process, because it needs C# callbacks that a container cannot run: Dialogporten looks up its answer in code, unknown requests are forwarded to the control panel, and each request gets a span in the caller's trace. `mock-acs` and `wiremock-linkmobility` are logic rather than lookups: they check the HMAC signature, send delivery reports to Service Bus or `sms`, pick the outcome from the recipient and copy each message to the Phone and Inbox tabs. Moving only the static mocks would add a container and lose the spans, for little gain. It becomes worth a look if mappings need to be changed while the stack runs, beyond what **Auto-reply** in the control panel does.
* **Mailpit** (`CommunityToolkit.Aspire.Hosting.MailPit`) is a container with an SMTP server and a webmail-like inbox. The email service sends through the ACS API, not SMTP, so `mock-acs` would have to relay each email to it. The Inbox tab already shows every email with its delivery status and an HTML preview. Mailpit could be added later as an optional relay, off by default, if we need to see emails as a real mail client renders them or check their HTML and spam score.

## Troubleshooting

* **`MSB4166: Child node exited prematurely` when a service starts**: an MSBuild worker crashed. Restart the service.
* **`no container with name or ID "notifications-db"`**: create the container as shown in [Prerequisites](#prerequisites).
* **Services start before the emulator is ready**: they wait for `servicebus` to be healthy. If it never becomes healthy, check its log and that nothing else is using ports 5672 or 5300 (or the ports in `ServiceBus:AmqpPort` and `ServiceBus:HealthPort`).
