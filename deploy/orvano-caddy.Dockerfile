# syntax=docker/dockerfile:1
# The orvano-caddy image (spec 0083): Caddy with the DNS provider plugins a self hoster may pick for the sites wildcard
# certificate. Build with the repo root as context: docker build -f deploy/orvano-caddy.Dockerfile .
# The final stage has no RUN step, so arm64 builds without emulation; xcaddy cross compiles on the builder's platform.

# Build stage. Each plugin is pinned by module version (the Go module proxy's version list).
FROM --platform=$BUILDPLATFORM caddy:2.11-builder@sha256:409a9e515de42fb07fda78ac23b0c37f75d6a039858c399cad3de5c1c97eeeeb AS build
ARG TARGETOS
ARG TARGETARCH
# XCADDY_SETCAP=0: the binary carries no file capability. compose.yaml runs it as a plain user with every capability
# dropped (spec 0101), and the kernel refuses to start a binary that asks for one it may not have.
RUN XCADDY_SETCAP=0 GOOS=$TARGETOS GOARCH=$TARGETARCH xcaddy build \
    --output /usr/bin/caddy \
    --with github.com/caddy-dns/cloudflare@v0.2.4 \
    --with github.com/caddy-dns/route53@v1.6.3 \
    --with github.com/caddy-dns/digitalocean@v0.0.0-20250606074528-04bde2867106 \
    --with github.com/caddy-dns/hetzner/v2@v2.0.1 \
    --with github.com/caddy-dns/porkbun@v0.3.1

# Final stage: the official image with only the built binary swapped in.
FROM caddy:2.11@sha256:ba5419d52b77fc3e52d78418342ed27f009d9d36dbae790d12a5dfbbde1b4ab7 AS final
ARG VERSION
LABEL org.opencontainers.image.source="https://github.com/orvanohq/orvano" \
      org.opencontainers.image.licenses="Apache-2.0" \
      org.opencontainers.image.version="${VERSION}" \
      org.opencontainers.image.description="Caddy for Orvano, with the Cloudflare, Route 53, DigitalOcean, Hetzner and Porkbun DNS plugins"
COPY --from=build /usr/bin/caddy /usr/bin/caddy
