# syntax=docker/dockerfile:1
# The orvano-executor image: runs sandboxed function code (the sandbox arrives with feature 54).
# Build with the repo root as context: docker build -f deploy/orvano-executor.Dockerfile .
# Spec 0002, "Images". The final stage has no RUN step, so arm64 builds without emulation.

# Build stage. Always runs on the builder's own processor and cross publishes for the target.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0.404@sha256:cf3f65c82e25016f002204a1940137934f5a368b4fa7084b6b744b08a4832eff AS build
ARG TARGETARCH
ARG VERSION
WORKDIR /src

# Restore first, from the build files and project files only, so this layer is cached until they change.
COPY global.json Directory.Build.props Directory.Packages.props NuGet.config .editorconfig ./
COPY server/src/Orvano.Wire/Orvano.Wire.csproj server/src/Orvano.Wire/
COPY server/src/Orvano.ServiceDefaults/Orvano.ServiceDefaults.csproj server/src/Orvano.ServiceDefaults/
COPY server/src/Orvano.Executor/Orvano.Executor.csproj server/src/Orvano.Executor/
RUN dotnet restore server/src/Orvano.Executor/Orvano.Executor.csproj -a $TARGETARCH

COPY server/src ./server/src
# An empty VERSION leaves <Version> from Directory.Build.props in force.
RUN dotnet publish server/src/Orvano.Executor/Orvano.Executor.csproj -c Release -a $TARGETARCH --no-restore -o /app -p:UseAppHost=false ${VERSION:+-p:Version=$VERSION}

# Final stage. Ubuntu chiseled (no shell, no package manager), extra variant (culture and time zone data).
FROM mcr.microsoft.com/dotnet/aspnet:10.0.15-noble-chiseled-extra@sha256:34effe1dcde0312696c4d45bcb8782f8b3f8dbc7b05510e4c80b3d7ba23252b6 AS final
ARG VERSION
LABEL org.opencontainers.image.source="https://github.com/orvanohq/orvano" \
      org.opencontainers.image.licenses="Apache-2.0" \
      org.opencontainers.image.version="${VERSION}"

WORKDIR /app
COPY --from=build /app ./

USER $APP_UID
EXPOSE 8080

# Liveness only, from the binary itself (no shell or curl in the image). Exec form, because there is no shell.
HEALTHCHECK --interval=10s --timeout=3s --retries=5 --start-period=20s \
  CMD ["dotnet", "Orvano.Executor.dll", "healthcheck"]

ENTRYPOINT ["dotnet", "Orvano.Executor.dll"]
