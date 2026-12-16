# syntax=docker/dockerfile:1
# The orvano image: API, realtime, worker, scheduler, MCP and console files in one process.
# Build with the repo root as context: docker build -f deploy/orvano.Dockerfile .
# Spec 0002, "Images". The final stage has no RUN step, so arm64 builds without emulation.

# Console stage (spec 0003, "Docker image"; Vite since spec 0074). The static build is the same for every processor, so it builds
# once on the builder's own platform. Keep the Node version in step with .nvmrc and pnpm with package.json.
FROM --platform=$BUILDPLATFORM node:26.13.0-slim@sha256:5adad64f9a1fca2d51972caa65983634c8a774eb300d72b20f7f2a0f60368072 AS console
RUN npm install -g pnpm@12.23.0
WORKDIR /src
# Every workspace manifest and the dependency patches (spec 0085), so the frozen lockfile matches. --ignore-scripts: the root prepare script
# installs git hooks, and there is no .git here.
COPY package.json pnpm-lock.yaml pnpm-workspace.yaml ./
COPY patches/ patches/
COPY console/package.json console/
COPY website/package.json website/
COPY sdks/ts/orvano/package.json sdks/ts/orvano/
COPY sdks/ts/management/package.json sdks/ts/management/
COPY examples/next/package.json examples/next/
COPY tools/alpha-gate/package.json tools/alpha-gate/
COPY tools/skills-eval/package.json tools/skills-eval/
RUN pnpm install --frozen-lockfile --ignore-scripts --filter @orvano/console...
# The console imports the generated management SDK from its source (spec 0015, "Console").
COPY sdks/ts ./sdks/ts
COPY console ./console
RUN pnpm --filter @orvano/console build

# Build stage. Always runs on the builder's own processor and cross publishes for the target.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0.404@sha256:cf3f65c82e25016f002204a1940137934f5a368b4fa7084b6b744b08a4832eff AS build
ARG TARGETARCH
ARG VERSION
WORKDIR /src

# Restore first, from the build files and project files only, so this layer is cached until they change.
COPY global.json Directory.Build.props Directory.Packages.props NuGet.config .editorconfig ./
COPY server/src/Orvano.Wire/Orvano.Wire.csproj server/src/Orvano.Wire/
COPY server/src/Orvano.Contracts/Orvano.Contracts.csproj server/src/Orvano.Contracts/
COPY server/src/Orvano.Infrastructure/Orvano.Infrastructure.csproj server/src/Orvano.Infrastructure/
COPY server/src/Orvano.ServiceDefaults/Orvano.ServiceDefaults.csproj server/src/Orvano.ServiceDefaults/
# Every module the Host references needs its project file here too, or publish finds no restore output for it.
COPY server/src/Modules/Orvano.Modules.Email/Orvano.Modules.Email.csproj server/src/Modules/Orvano.Modules.Email/
COPY server/src/Modules/Orvano.Modules.Auth/Orvano.Modules.Auth.csproj server/src/Modules/Orvano.Modules.Auth/
COPY server/src/Modules/Orvano.Modules.Projects/Orvano.Modules.Projects.csproj server/src/Modules/Orvano.Modules.Projects/
COPY server/src/Modules/Orvano.Modules.Database/Orvano.Modules.Database.csproj server/src/Modules/Orvano.Modules.Database/
COPY server/src/Modules/Orvano.Modules.Ai/Orvano.Modules.Ai.csproj server/src/Modules/Orvano.Modules.Ai/
COPY server/src/Modules/Orvano.Modules.Storage/Orvano.Modules.Storage.csproj server/src/Modules/Orvano.Modules.Storage/
COPY server/src/Modules/Orvano.Modules.Realtime/Orvano.Modules.Realtime.csproj server/src/Modules/Orvano.Modules.Realtime/
COPY server/src/Modules/Orvano.Modules.Webhooks/Orvano.Modules.Webhooks.csproj server/src/Modules/Orvano.Modules.Webhooks/
COPY server/src/Modules/Orvano.Modules.Functions/Orvano.Modules.Functions.csproj server/src/Modules/Orvano.Modules.Functions/
COPY server/src/Modules/Orvano.Modules.Logs/Orvano.Modules.Logs.csproj server/src/Modules/Orvano.Modules.Logs/
COPY server/src/Modules/Orvano.Modules.Usage/Orvano.Modules.Usage.csproj server/src/Modules/Orvano.Modules.Usage/
COPY server/src/Modules/Orvano.Modules.Backups/Orvano.Modules.Backups.csproj server/src/Modules/Orvano.Modules.Backups/
COPY server/src/Modules/Orvano.Modules.GitHub/Orvano.Modules.GitHub.csproj server/src/Modules/Orvano.Modules.GitHub/
COPY server/src/Modules/Orvano.Modules.Sites/Orvano.Modules.Sites.csproj server/src/Modules/Orvano.Modules.Sites/
COPY server/src/Orvano.Host/Orvano.Host.csproj server/src/Orvano.Host/
RUN dotnet restore server/src/Orvano.Host/Orvano.Host.csproj -a $TARGETARCH

COPY server/src ./server/src
# The Ai module builds the docs pages, their samples and the function starters into the server (spec 0069).
COPY website/src/content/docs ./website/src/content/docs
COPY website/samples ./website/samples
COPY runtimes ./runtimes
# The skills pack the Ai module serves through get_skill (spec 0078).
COPY skills ./skills
# An empty VERSION leaves <Version> from Directory.Build.props in force.
RUN dotnet publish server/src/Orvano.Host/Orvano.Host.csproj -c Release -a $TARGETARCH --no-restore -o /app -p:UseAppHost=false ${VERSION:+-p:Version=$VERSION}
# The file storage folder (spec 0041), the function sources folder (spec 0055), the site files (spec 0076) and the
# local backups (spec 0092), made here because the final image
# has no shell. A new named volume mounted on one takes its owner and mode, so the app user can write there.
RUN mkdir -p /storage /functions /sites /backups

# Spec 0092: pg_dump and pg_restore 17 for backups and restores, from the official image pinned by digest (its glibc is
# older than the chiseled Ubuntu base's, so its binaries run there). The final stage copies them and their whole shared
# library closure except glibc's own libraries into /opt/orvano/pgtools; Orvano sets LD_LIBRARY_PATH for those children only.
FROM postgres:17-bookworm@sha256:1eff563f6c868b9b433566e9f3cf6e5c79fbd3b95bf70ec7277d376cdbfc50d7 AS pgtools

# Final stage. Ubuntu chiseled (no shell, no package manager), extra variant (culture and time zone data).
FROM mcr.microsoft.com/dotnet/aspnet:10.0.15-noble-chiseled-extra@sha256:34effe1dcde0312696c4d45bcb8782f8b3f8dbc7b05510e4c80b3d7ba23252b6 AS final
ARG VERSION
LABEL org.opencontainers.image.source="https://github.com/orvanohq/orvano" \
      org.opencontainers.image.licenses="Apache-2.0" \
      org.opencontainers.image.version="${VERSION}"

WORKDIR /app
COPY --from=build /app ./
COPY --from=console /src/console/out /app/console
COPY --from=build --chown=1654:1654 --chmod=700 /storage /var/lib/orvano/storage
COPY --from=build --chown=1654:1654 --chmod=700 /functions /var/lib/orvano/functions
COPY --from=build --chown=1654:1654 --chmod=700 /sites /var/lib/orvano/sites
COPY --from=build --chown=1654:1654 --chmod=700 /backups /var/lib/orvano/backups
COPY --from=pgtools /usr/lib/postgresql/17/bin/pg_dump /usr/lib/postgresql/17/bin/pg_restore /opt/orvano/pgtools/bin/
COPY --from=pgtools /usr/lib/*-linux-gnu/libpq.so.5 \
    /usr/lib/*-linux-gnu/libgssapi_krb5.so.2 \
    /usr/lib/*-linux-gnu/libkrb5.so.3 \
    /usr/lib/*-linux-gnu/libk5crypto.so.3 \
    /usr/lib/*-linux-gnu/libkrb5support.so.0 \
    /usr/lib/*-linux-gnu/libcom_err.so.2 \
    /usr/lib/*-linux-gnu/libkeyutils.so.1 \
    /usr/lib/*-linux-gnu/libldap-2.5.so.0 \
    /usr/lib/*-linux-gnu/liblber-2.5.so.0 \
    /usr/lib/*-linux-gnu/libsasl2.so.2 \
    /usr/lib/*-linux-gnu/libgnutls.so.30 \
    /usr/lib/*-linux-gnu/libp11-kit.so.0 \
    /usr/lib/*-linux-gnu/libidn2.so.0 \
    /usr/lib/*-linux-gnu/libunistring.so.2 \
    /usr/lib/*-linux-gnu/libtasn1.so.6 \
    /usr/lib/*-linux-gnu/libnettle.so.8 \
    /usr/lib/*-linux-gnu/libhogweed.so.6 \
    /usr/lib/*-linux-gnu/libgmp.so.10 \
    /usr/lib/*-linux-gnu/libffi.so.8 \
    /usr/lib/*-linux-gnu/libssl.so.3 \
    /usr/lib/*-linux-gnu/libcrypto.so.3 \
    /usr/lib/*-linux-gnu/libz.so.1 \
    /usr/lib/*-linux-gnu/liblz4.so.1 \
    /usr/lib/*-linux-gnu/libzstd.so.1 \
    /opt/orvano/pgtools/lib/

USER $APP_UID
EXPOSE 8080

# Liveness only, from the binary itself (no shell or curl in the image). Exec form, because there is no shell.
HEALTHCHECK --interval=10s --timeout=3s --retries=5 --start-period=20s \
  CMD ["dotnet", "Orvano.Host.dll", "healthcheck"]

ENTRYPOINT ["dotnet", "Orvano.Host.dll"]
