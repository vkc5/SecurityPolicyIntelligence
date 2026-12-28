# syntax=docker/dockerfile:1
# Security Policy Intelligence API (with the OCR worker) and the EF Core migration bundle.
# Build context: repository root.
#   docker build -f src/SecurityPolicy.Api/Dockerfile --target runtime  -t spi-api .
#   docker build -f src/SecurityPolicy.Api/Dockerfile --target migrator -t spi-migrate .
# No secrets are baked in: all configuration comes from the environment at run time.
ARG SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:9.0.312-noble
ARG ASPNET_IMAGE=mcr.microsoft.com/dotnet/aspnet:9.0-noble
ARG DEPS_IMAGE=mcr.microsoft.com/dotnet/runtime-deps:9.0-noble

FROM ${SDK_IMAGE} AS build
WORKDIR /src
COPY global.json NuGet.Config Directory.Build.props ./
COPY .config/ .config/
COPY src/ src/
RUN dotnet restore src/SecurityPolicy.Api/SecurityPolicy.Api.csproj --configfile NuGet.Config
# Publish also builds the OCR worker and copies it to /app/ocr-worker (SecurityPolicy.Api.csproj, CopyOcrWorkerToPublish).
RUN dotnet publish src/SecurityPolicy.Api/SecurityPolicy.Api.csproj -c Release --no-restore -o /app \
 && test -f /app/ocr-worker/SecurityPolicy.OcrWorker.dll

# Tesseract language data (tessdata_best 4.1.0), checksums as in scripts/Initialize-Ocr.ps1.
FROM ${SDK_IMAGE} AS tessdata
WORKDIR /tessdata
RUN curl -fsSLO https://github.com/tesseract-ocr/tessdata_best/raw/4.1.0/eng.traineddata \
 && curl -fsSLO https://github.com/tesseract-ocr/tessdata_best/raw/4.1.0/ara.traineddata \
 && printf '%s  %s\n%s  %s\n' \
      8280aed0782fe27257a68ea10fe7ef324ca0f8d85bd2fd145d1c2b560bcb66ba eng.traineddata \
      ab9d157d8e38ca00e7e39c7d5363a5239e053f5b0dbdb3167dde9d8124335896 ara.traineddata | sha256sum -c -

# EF Core migration bundle. The dummy connection string only satisfies the API's startup check while the EF tools
# build the model; nothing connects during the build and the value is not kept in the bundle image.
FROM build AS migrator-build
RUN dotnet tool restore \
 && ConnectionStrings__Database="Host=build;Database=build;Username=build;Password=build" \
    dotnet ef migrations bundle --project src/SecurityPolicy.Infrastructure --startup-project src/SecurityPolicy.Api \
      --configuration Release --runtime linux-x64 --self-contained --output /out/efbundle

FROM ${DEPS_IMAGE} AS migrator
COPY --from=migrator-build /out/efbundle /efbundle
USER $APP_UID
ENTRYPOINT ["/efbundle"]

FROM ${ASPNET_IMAGE} AS runtime
# TesseractOCR 5.5.1 ships Windows natives only. On Linux its loader looks for "x64/libleptonica-1.85.0.dll.so" and
# "x64/libtesseract55.dll.so" next to the OCR worker and loads them through "libdl.so", so link Ubuntu's libraries
# under those names (verified 2026-12-28: Ubuntu 24.04 tesseract 5.3.4 + leptonica 1.82 recognize a test page).
RUN apt-get update \
 && apt-get install -y --no-install-recommends libtesseract5 liblept5 curl ca-certificates \
 && rm -rf /var/lib/apt/lists/* \
 && ln -sf /usr/lib/x86_64-linux-gnu/libdl.so.2 /usr/lib/x86_64-linux-gnu/libdl.so \
 && mkdir -p /data/documents /data/keys \
 && chown -R $APP_UID:$APP_UID /data
COPY --from=tessdata /tessdata /opt/tessdata
COPY --from=build /app /app
RUN mkdir -p /app/ocr-worker/x64 \
 && ln -sf /usr/lib/x86_64-linux-gnu/liblept.so.5 /app/ocr-worker/x64/libleptonica-1.85.0.dll.so \
 && ln -sf /usr/lib/x86_64-linux-gnu/libtesseract.so.5 /app/ocr-worker/x64/libtesseract55.dll.so
WORKDIR /app
ENV ASPNETCORE_HTTP_PORTS= \
    DOTNET_NOLOGO=true \
    DocumentStorage__RootPath=/data/documents \
    DataProtection__KeysPath=/data/keys \
    DocumentProcessing__Ocr__TessdataPath=/opt/tessdata
USER $APP_UID
EXPOSE 7002
ENTRYPOINT ["dotnet", "SecurityPolicy.Api.dll"]
