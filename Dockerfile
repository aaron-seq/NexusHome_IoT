# Multi-stage Dockerfile for the NexusHome IoT Platform.

# ---------------------------------------------------------------------------
# Build
# ---------------------------------------------------------------------------
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Restore first against the project files alone so the layer is reused whenever
# only source files change. Publishing the API also publishes the web client.
COPY ["NexusHome.IoT.csproj", "./"]
COPY ["NexusHome.Web/NexusHome.Web.csproj", "NexusHome.Web/"]
RUN dotnet restore "NexusHome.IoT.csproj"

COPY . .
RUN dotnet publish "NexusHome.IoT.csproj" -c Release -o /app/publish --no-restore

# ---------------------------------------------------------------------------
# Simulated devices, only for demo/compose.yml
# ---------------------------------------------------------------------------
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build-simulator
WORKDIR /src
COPY Directory.Build.props ./
COPY NexusHome.Simulator/ NexusHome.Simulator/
RUN dotnet publish NexusHome.Simulator -c Release -o /app/publish

FROM mcr.microsoft.com/dotnet/runtime:11.0 AS simulator
WORKDIR /app
COPY --from=build-simulator /app/publish .
USER app
ENTRYPOINT ["dotnet", "NexusHome.Simulator.dll"]

# ---------------------------------------------------------------------------
# Runtime. The last stage, because a build without a target makes that one.
# ---------------------------------------------------------------------------
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app

# curl is not present in the aspnet runtime image but the container health
# check and docker compose both rely on it.
RUN apt-get update \
    && apt-get install -y --no-install-recommends curl \
    && rm -rf /var/lib/apt/lists/*

RUN groupadd --system --gid 1001 nexusgroup \
    && useradd --system --uid 1001 --gid nexusgroup nexususer

COPY --from=build /app/publish .

# Writable paths must be owned by the runtime user; the application writes
# SQLite/dev data here and would otherwise fail with permission errors.
RUN mkdir -p /app/data /app/uploads /app/certificates \
    && chown -R nexususer:nexusgroup /app

USER nexususer

ENV ASPNETCORE_ENVIRONMENT=Production \
    ASPNETCORE_URLS=http://+:8080 \
    DOTNET_RUNNING_IN_CONTAINER=true

EXPOSE 8080

# The API answers only after it has upgraded the database. That can take long, and a failed check
# before the first good one does not count during the start period.
HEALTHCHECK --interval=30s --timeout=10s --start-period=10m --retries=3 \
    CMD curl -fsS http://localhost:8080/health/live || exit 1

ENTRYPOINT ["dotnet", "NexusHome.IoT.dll"]
