# Use the official .NET SDK image with Alpine Linux as a base image
FROM mcr.microsoft.com/dotnet/sdk:11.0.101-alpine3.24@sha256:92a0af16d2c12d44bcbac29e985153764654e7242a42f3627cb5e03aa0a71a73 AS build

# Set the working directory in the container
WORKDIR /app

# CPM / build configuration
COPY Directory.Packages.props ./
COPY Directory.Build.props ./
COPY Directory.Build.targets ./
COPY global.json ./

# Copy csproj and restore as distinct layers
# Paths mirror the repo structure so cross-component project references resolve correctly
COPY components/email-service/src/Altinn.Notifications.Email/*.csproj ./components/email-service/src/Altinn.Notifications.Email/
COPY components/email-service/src/Altinn.Notifications.Email.Core/*.csproj ./components/email-service/src/Altinn.Notifications.Email.Core/
COPY components/email-service/src/Altinn.Notifications.Email.Integrations/*.csproj ./components/email-service/src/Altinn.Notifications.Email.Integrations/
COPY components/shared/src/Altinn.Notifications.Shared/*.csproj ./components/shared/src/Altinn.Notifications.Shared/

RUN dotnet restore -p:Configuration=Release ./components/email-service/src/Altinn.Notifications.Email/Altinn.Notifications.Email.csproj

# Copy the remaining source code and build the application
COPY components/email-service/src ./components/email-service/src
COPY components/shared/src ./components/shared/src

RUN dotnet publish --no-restore -c Release -o out \
    ./components/email-service/src/Altinn.Notifications.Email/Altinn.Notifications.Email.csproj

# Use the official .NET runtime image with Alpine Linux as a base image
FROM mcr.microsoft.com/dotnet/aspnet:11.0.1-alpine3.24@sha256:2ed709f1f77e0d3fd033bbf28d8b183ad636e0fe7aae11eb6a58c78b5d5ea11c AS final

EXPOSE 5091

WORKDIR /app

# Workaround for CVE-2026-124747, CVE-2026-38754 and CVE-2026-140044 until the base image ships
# busybox 1.37.0-r35 or later. Remove when it does: https://github.com/Altinn/altinn-notifications/issues/2190
RUN apk add --no-cache "busybox>=1.37.0-r35" "busybox-binsh>=1.37.0-r35" "ssl_client>=1.37.0-r35"

COPY --from=build /app/out ./

# setup the user and group
# the user will have no password, using shell /bin/false and using the group dotnet
RUN addgroup -g 3000 dotnet && adduser -u 1000 -G dotnet -D -s /bin/false dotnet

# update permissions of files if necessary before becoming dotnet user
USER dotnet

RUN mkdir /tmp/logtelemetry

# Run the application
ENTRYPOINT [ "dotnet", "Altinn.Notifications.Email.dll" ]