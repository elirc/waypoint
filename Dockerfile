# syntax=docker/dockerfile:1
# Build:  docker build -t waypoint .
# Run:    docker run -p 8080:8080 -e ConnectionStrings__Default="Host=…;Database=waypoint;Username=…;Password=…" waypoint
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
# Restore first, from project files only, so the layer is cached until dependencies change.
COPY Directory.Build.props Directory.Packages.props ./
COPY src/Waypoint.Domain/Waypoint.Domain.csproj src/Waypoint.Domain/
COPY src/Waypoint.Application/Waypoint.Application.csproj src/Waypoint.Application/
COPY src/Waypoint.Infrastructure/Waypoint.Infrastructure.csproj src/Waypoint.Infrastructure/
COPY src/Waypoint.Web/Waypoint.Web.csproj src/Waypoint.Web/
RUN dotnet restore src/Waypoint.Web/Waypoint.Web.csproj
COPY src/ src/
RUN dotnet publish src/Waypoint.Web/Waypoint.Web.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=build /app ./
# Uploaded files live on a volume, never in the image layer.
RUN mkdir -p /data/files /data/keys && chown -R $APP_UID /data
ENV ASPNETCORE_HTTP_PORTS=8080 \
    Storage__RootPath=/data/files \
    DataProtection__KeysPath=/data/keys \
    DOTNET_gcServer=0
VOLUME /data
EXPOSE 8080
# Run as the image's built-in non-root user.
USER $APP_UID
# Health: GET /health/live (process up) and /health/ready (database reachable) — probe them from the orchestrator.
ENTRYPOINT ["dotnet", "Waypoint.Web.dll"]