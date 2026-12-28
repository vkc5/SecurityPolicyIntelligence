# syntax=docker/dockerfile:1
# Security Policy Intelligence Web app. Build context: repository root.
#   docker build -f src/SecurityPolicy.Web/Dockerfile -t spi-web .
# No secrets are baked in: all configuration comes from the environment at run time.
ARG SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:9.0.312-noble
ARG ASPNET_IMAGE=mcr.microsoft.com/dotnet/aspnet:9.0-noble

FROM ${SDK_IMAGE} AS build
WORKDIR /src
COPY global.json NuGet.Config Directory.Build.props ./
COPY src/ src/
RUN dotnet restore src/SecurityPolicy.Web/SecurityPolicy.Web.csproj --configfile NuGet.Config
RUN dotnet publish src/SecurityPolicy.Web/SecurityPolicy.Web.csproj -c Release --no-restore -o /app

FROM ${ASPNET_IMAGE} AS runtime
RUN apt-get update && apt-get install -y --no-install-recommends curl ca-certificates \
 && rm -rf /var/lib/apt/lists/* \
 && mkdir -p /data/keys && chown -R $APP_UID:$APP_UID /data
COPY --from=build /app /app
WORKDIR /app
ENV ASPNETCORE_HTTP_PORTS= \
    DOTNET_NOLOGO=true \
    DataProtection__KeysPath=/data/keys
USER $APP_UID
EXPOSE 7001
ENTRYPOINT ["dotnet", "SecurityPolicy.Web.dll"]
