# Keycloak version, and the magic-link release built for that same Keycloak version. The provider is a
# compiled extension: a jar whose `keycloak.version` differs can still load but silently miss factories,
# which then blows up at login time ("Unable to find factory for AuthenticatorFactory: ...").
# Latest release per Keycloak version:
#   https://repo1.maven.org/maven2/io/phasetwo/keycloak/keycloak-magic-link/maven-metadata.xml
#   curl -sS .../keycloak-magic-link/<version>/keycloak-magic-link-<version>.pom | grep keycloak.version
ARG KEYCLOAK_VERSION=26.8.2
ARG MAGIC_LINK_VERSION=0.102

# Stage 1: The Fetcher
FROM registry.access.redhat.com/ubi9-minimal:latest AS fetcher
ARG MAGIC_LINK_VERSION

# -f makes a missing artifact (wrong version, moved group, deleted release) fail the build instead of
# writing an HTML error page into /opt/keycloak/providers; the PK check proves it is a real archive.
RUN curl -fsSL --retry 3 \
        -o /tmp/keycloak-magic-link.jar \
        "https://repo1.maven.org/maven2/io/phasetwo/keycloak/keycloak-magic-link/${MAGIC_LINK_VERSION}/keycloak-magic-link-${MAGIC_LINK_VERSION}.jar" \
    && [ "$(head -c 2 /tmp/keycloak-magic-link.jar)" = "PK" ]

# Stage 1: Build & Optimize
FROM quay.io/keycloak/keycloak:${KEYCLOAK_VERSION} AS builder

# Build-time options
ENV KC_DB=postgres
ENV KC_HEALTH_ENABLED=true
ENV KC_METRICS_ENABLED=true
# Copy the fetched JAR from the fetcher stage
COPY --from=fetcher /tmp/keycloak-magic-link.jar /opt/keycloak/providers

# 2. Run the build step to optimize the image
RUN /opt/keycloak/bin/kc.sh build

# Stage 2: Final runtime image
FROM quay.io/keycloak/keycloak:${KEYCLOAK_VERSION}
COPY --from=builder /opt/keycloak/ /opt/keycloak/
COPY keycloak/themes/syncup /opt/keycloak/themes/syncup

# Use --optimized to skip the build step at container startup
# Note: Hostname and DB connection info will still come from your Compose env vars
ENTRYPOINT ["/opt/keycloak/bin/kc.sh", "start", "--optimized", "--import-realm"]
