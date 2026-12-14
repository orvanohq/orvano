# syntax=docker/dockerfile:1
# The orvano-caddy image (spec 0083): Caddy with the DNS provider plugins a self hoster may pick for the sites wildcard
# certificate. Build with the repo root as context: docker build -f deploy/orvano-caddy.Dockerfile .
# The final stage has no RUN step, so arm64 builds without emulation; xcaddy cross compiles on the builder's platform.

# Build stage. Each plugin is pinned by module version (the Go module proxy's version list).
FROM --platform=$BUILDPLATFORM caddy:2.11-builder AS build
ARG TARGETOS
ARG TARGETARCH
RUN GOOS=$TARGETOS GOARCH=$TARGETARCH xcaddy build \
    --output /usr/bin/caddy \
    --with github.com/caddy-dns/cloudflare@v0.2.4 \
    --with github.com/caddy-dns/route53@v1.6.3 \
    --with github.com/caddy-dns/digitalocean@v0.0.0-20250606074528-04bde2867106 \
    --with github.com/caddy-dns/hetzner/v2@v2.0.1 \
    --with github.com/caddy-dns/porkbun@v0.3.1

# Final stage: the official image with only the built binary swapped in.
FROM caddy:2.11 AS final
ARG VERSION
LABEL org.opencontainers.image.source="https://github.com/orvanohq/orvano" \
      org.opencontainers.image.licenses="Apache-2.0" \
      org.opencontainers.image.version="${VERSION}" \
      org.opencontainers.image.description="Caddy for Orvano, with the Cloudflare, Route 53, DigitalOcean, Hetzner and Porkbun DNS plugins"
COPY --from=build /usr/bin/caddy /usr/bin/caddy
