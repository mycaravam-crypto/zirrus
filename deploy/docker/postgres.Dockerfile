# syntax=docker/dockerfile:1

# Temporary security overlay for PostgreSQL 18.
# Remove when the official upstream image passes the vulnerability gate.
FROM postgres:18@sha256:5bf055c7e002b432aea71501b03b09c53097f68e4456a87529efb48637fae579

RUN --mount=type=secret,id=corporate_ca \
    set -eu; \
    apt-get update; \
    apt-get install -y --no-install-recommends ca-certificates; \
    find /etc/apt/sources.list.d -type f \
        \( -name '*.list' -o -name '*.sources' \) \
        -exec sed -i 's|http://|https://|g' {} +; \
    if [ -f /etc/apt/sources.list ]; then \
        sed -i 's|http://|https://|g' /etc/apt/sources.list; \
    fi; \
    ca=/etc/ssl/certs/ca-certificates.crt; \
    test -s "$ca"; \
    if [ -s /run/secrets/corporate_ca ]; then \
        cat "$ca" /run/secrets/corporate_ca > /tmp/ca-bundle.crt; \
        ca=/tmp/ca-bundle.crt; \
    fi; \
    apt-get -o Acquire::https::CaInfo="$ca" update; \
    apt-get -o Acquire::https::CaInfo="$ca" install \
        -y --no-install-recommends --only-upgrade \
        libssl3t64=3.5.10-1~deb13u1 \
        openssl=3.5.10-1~deb13u1 \
        openssl-provider-legacy=3.5.10-1~deb13u1 \
        libzstd1=1.5.7+dfsg-1+deb13u1 \
        zstd=1.5.7+dfsg-1+deb13u1; \
    rm -rf /var/lib/apt/lists/*; \
    rm -f /tmp/ca-bundle.crt
