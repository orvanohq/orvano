# syntax=docker/dockerfile:1
# The orvano-runtime-dotnet10 image (spec 0055, AC-2): the .NET 10 SDK on Ubuntu noble, pinned by digest, with Orvano's
# build script and HTTP shim. Builds start from it and the built function runs on it, both inside the executor's
# sandbox, which sets the user (10001), the commands and the proxy. No RUN step, so arm64 builds without emulation.
# Build with the repo root as context: docker build -f deploy/orvano-runtime-dotnet10.Dockerfile .
FROM mcr.microsoft.com/dotnet/sdk:10.0.405-noble@sha256:aff8e56307cc2389d1b07d60a2d9512402361d445be6e24630e1edf89ae50bcd
ARG VERSION
LABEL org.opencontainers.image.title="orvano-runtime-dotnet10" \
      org.opencontainers.image.source="https://github.com/orvanohq/orvano" \
      org.opencontainers.image.licenses="Apache-2.0" \
      org.opencontainers.image.version="${VERSION}" \
      dev.orvano.runtime="dotnet10"

# Only run time variables: HOME on the one writable folder, no telemetry, no banner. HttpClient reads the proxy itself.
ENV HOME=/tmp \
    DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_NOLOGO=1

COPY --chmod=755 runtimes/dotnet10/bin/ /opt/orvano/bin/
COPY --chmod=755 runtimes/dotnet10/shim/ /opt/orvano/shim/
