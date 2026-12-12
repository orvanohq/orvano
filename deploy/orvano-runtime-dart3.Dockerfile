# syntax=docker/dockerfile:1
# The orvano-runtime-dart3 image (spec 0055, AC-2): the Dart 3 SDK, pinned by digest, with Orvano's build script and
# HTTP shim. Builds start from it and the built function runs on it, both inside the executor's sandbox, which sets
# the user (10001), the commands and the proxy. No RUN step, so arm64 builds without emulation.
# Build with the repo root as context: docker build -f deploy/orvano-runtime-dart3.Dockerfile .
FROM dart:3.14.3@sha256:31b42c0bb0560957418577584c6f4d58f18dd418732a44e44e37b87799e67222
ARG VERSION
LABEL org.opencontainers.image.title="orvano-runtime-dart3" \
      org.opencontainers.image.source="https://github.com/orvanohq/orvano" \
      org.opencontainers.image.licenses="Apache-2.0" \
      org.opencontainers.image.version="${VERSION}" \
      dev.orvano.runtime="dart3"

# Only run time variables: HOME on the one writable folder. The shim sends HttpClient through the proxy itself.
ENV HOME=/tmp

COPY --chmod=755 runtimes/dart3/bin/ /opt/orvano/bin/
COPY --chmod=755 runtimes/dart3/shim/ /opt/orvano/shim/
