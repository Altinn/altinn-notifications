# Getting Started

This guide will help you set up your development environment and get started with **Altinn Notifications**.

## 🚀 Quick Overview

This repository uses a mono-repo structure, consolidating multiple services into one Place.
You can work on the entire system using the root solution or focus on individual components using their specific solutions.

| Solution | File Path | Purpose |
| :--- | :--- | :--- |
| **Full Stack** | `Altinn.Notifications.slnx` | Work on API, Email, SMS, and Tools simultaneously. |
| **API** | `components/api/Altinn.Notifications.API.slnx` | Core Notification API logic. |
| **Shared** | `components/shared/Altinn.Notifications.Shared.slnx` | Shared library used across components. |
| **Email Service** | `components/email-service/Altinn.Notifications.Email.slnx` | Email sending and processing. |
| **SMS Service** | `components/sms-service/Altinn.Notifications.Sms.slnx` | SMS sending and processing. |
| **Tools** | `tools/Altinn.Notifications.Tools.slnx` | Utility and maintenance tools. |

---

## 🛠 Prerequisites

Ensure you have the following installed:

*   **[.NET 11.0 SDK](https://dotnet.microsoft.com/download/dotnet/11.0)** – Required to build and run the code.
*   **[Podman](https://podman.io/) (Preferred) or [Docker](https://www.docker.com/get-started)** – For running local infrastructure (ASB emulator and its dependencies).
*   **[PostgreSQL](https://www.postgresql.org/download/) & [pgAdmin](https://www.pgadmin.org/download/)** – Database and management tool.
*   **IDE:** [Visual Studio](https://visualstudio.microsoft.com/) or [Visual Studio Code](https://code.visualstudio.com/).
*   **[Git](https://git-scm.com/)** – Version control.

---

## 🏗 Setup & Installation

### 1. Clone the Repository

```bash
git clone https://github.com/Altinn/altinn-notifications.git
cd altinn-notifications
```

### 2. Azure Service Bus Emulator Setup

Altinn Notifications uses Azure Service Bus for message queuing. A local ASB emulator is available for development. The `tools/asb-emulator/.env` file is pre-configured with local dev defaults. Note that the emulator exposes AMQP on port `5672` and an HTTP management endpoint on port `5300`. The connection string for local development is pre-configured in `appsettings.Development.json` of each service.

**Podman (Preferred):**
```bash
cd tools/asb-emulator
podman compose up -d
```

**Docker:**
```bash
cd tools/asb-emulator
docker compose up -d
```

> 🎯 **Tip:** Use [PurpleExplorer](https://github.com/philipmat/PurpleExplorer) to browse queues and messages. It supports the `UseDevelopmentEmulator=true` flag for the local emulator connection string.

### 3. Database Setup (PostgreSQL)

1.  Ensure PostgreSQL is running.
2.  Open **pgAdmin** and connect to your local server.
3.  Create a new database named: `notificationsdb`
4.  Create the following **Login/Group Roles** (set password to `Password` for local dev):
    *   `platform_notifications_admin` (Grant: `Superuser`, `Can login`)
    *   `platform_notifications` (Grant: `Can login`)

The local connection strings use `Host=127.0.0.1;Port=5432`, so PostgreSQL must listen on IPv4 port 5432. A container published with `-p 127.0.0.1:5432:5432` or `-p 5432:5432` works. The strings avoid `localhost` because on Windows it resolves to `::1` first, and when nothing listens there each new connection waits about 2 seconds before falling back to IPv4.

---

## 🏃 Running the Application

### Option A: Run Everything (Visual Studio)

1.  Open `Altinn.Notifications.slnx` in Visual Studio.
2.  Set the **Startup Projects** to multiple:
    *   `Altinn.Notifications` (API)
    *   `Altinn.Notifications.Email` (Email Worker)
    *   `Altinn.Notifications.Sms` (Sms Worker)
3.  Press **F5** to debug.

### Option B: Run Specific Components (CLI)

You can run individual services from the command line.

**1.  Notifications API**
   *   URL: `http://localhost:5090/`
   *   Swagger: `http://localhost:5090/swagger`

   ```bash
   cd components/api/src/Altinn.Notifications
   dotnet run
   ```

**2. Email Service**

   ```bash
   cd components/email-service/src/Altinn.Notifications.Email
   dotnet run
   ```

**3. SMS Service**

   ```bash
   cd components/sms-service/src/Altinn.Notifications.Sms
   dotnet run
   ```

### Option C: Run Everything with Aspire

Requires the [Aspire CLI](https://aspire.dev/get-started/install-cli/) 17 or later and Podman or Docker.

The app host in `tools/aspire` starts the Postgres container `notifications-db` and the Service Bus emulator (via `tools/asb-emulator`) in Podman or Docker if they are not already running, then starts the API, Email and SMS services. Logs, traces and metrics from all three services show up in the Aspire dashboard.

```bash
cd tools/aspire
aspire run
```

Stopping Aspire stops the services, but the containers keep running.

The `notifications-db` container must already exist with the database and roles from [Database Setup](#3-database-setup-postgresql).

See the [Aspire how-to](tools/aspire/how-to.md) for common tasks, and [tools/aspire/README.md](tools/aspire/README.md) for the dashboard actions (running tests, restart alerts, switching a service to the cluster) and troubleshooting.

---

## ⚙️ Configuration (User Secrets)

To enable end-to-end functionality (like actually sending emails or SMS), you need to configure connection strings and credentials. We use **User Secrets** to keep these out of source control.

### Email Service (Azure Communication Services)

1.  Obtain an ACS connection string from the Azure Portal.
2.  Run:

```bash
cd components/email-service/src/Altinn.Notifications.Email
dotnet user-secrets init
dotnet user-secrets set "CommunicationServicesSettings:ConnectionString" "<your-connection-string>"
```

### SMS Service (Link Mobility)

1.  Obtain Link Mobility gateway credentials.
2.  Run:

```bash
cd components/sms-service/src/Altinn.Notifications.Sms
dotnet user-secrets init
dotnet user-secrets set "SmsGatewaySettings:Username" "<username>"
dotnet user-secrets set "SmsGatewaySettings:Password" "<password>"
dotnet user-secrets set "SmsDeliveryReportSettings:Username" "<username>"
dotnet user-secrets set "SmsDeliveryReportSettings:Password" "<password>"
```

---

## 🧪 Testing

### Running Unit & Integration Tests

You can run tests for the entire solution or per component.

**Full Suite:**
```bash
dotnet test Altinn.Notifications.slnx
```

**Per Component:**
```bash
dotnet test components/api/Altinn.Notifications.API.slnx
dotnet test components/shared/Altinn.Notifications.Shared.slnx
dotnet test components/email-service/Altinn.Notifications.Email.slnx
dotnet test components/sms-service/Altinn.Notifications.Sms.slnx
```

### API Testing with Bruno

We use [Bruno](https://www.usebruno.com/) for API testing.
1.  Navigate to `components/api/test/bruno`.
2.  Copy `.env.sample` to `.env` and configure your local environment variables.
3.  Open the collection in Bruno to run requests.

---

## 📦 Containerization

To build container images locally:

**Podman:**
```bash
podman build -t notifications-api -f components/api/Dockerfile .
podman build -t notifications-email -f components/email-service/Dockerfile .
podman build -t notifications-sms -f components/sms-service/Dockerfile .
```

**Docker:**
```bash
docker build -t notifications-api -f components/api/Dockerfile .
docker build -t notifications-email -f components/email-service/Dockerfile .
docker build -t notifications-sms -f components/sms-service/Dockerfile .
```

---

## 📚 Additional Resources

*   [Architecture Documentation](docs/architecture/)
*   [API Readme](components/api/README.md)
*   [Email Service Readme](components/email-service/README.md)
*   [SMS Service Readme](components/sms-service/README.md)
