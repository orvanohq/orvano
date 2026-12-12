# syntax=docker/dockerfile:1
# The orvano-runtime-node22 image (spec 0055, AC-2): Node.js 22 on Debian trixie slim, pinned by digest, with Orvano's
# build script and HTTP shim. Builds start from it and the built function runs on it, both inside the executor's
# sandbox, which sets the user (10001), the commands and the proxy. No RUN step, so arm64 builds without emulation.
# Build with the repo root as context: docker build -f deploy/orvano-runtime-node22.Dockerfile .
FROM node:22.24.0-trixie-slim@sha256:8aab0e10f343ab58893adc2250a47ec2bd1d3bf0d255e2d971a3045abbaea4e1
ARG VERSION
LABEL org.opencontainers.image.title="orvano-runtime-node22" \
      org.opencontainers.image.source="https://github.com/orvanohq/orvano" \
      org.opencontainers.image.licenses="Apache-2.0" \
      org.opencontainers.image.version="${VERSION}" \
      dev.orvano.runtime="node22"

# Only run time variables: HOME on the one writable folder, and fetch plus node:http(s) through HTTP(S)_PROXY, without
# the experimental warning Node prints for that on every start (it would fill each build log and every run's output).
ENV HOME=/tmp \
    NODE_USE_ENV_PROXY=1 \
    NODE_OPTIONS=--disable-warning=UNDICI-EHPA

COPY --chmod=755 runtimes/node22/bin/ /opt/orvano/bin/
COPY --chmod=755 runtimes/node22/shim/ /opt/orvano/shim/
