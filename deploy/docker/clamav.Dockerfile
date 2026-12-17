# syntax=docker/dockerfile:1
# Preserve the upstream ClamAV entrypoint and signature handling; patch Alpine packages at build time.
FROM clamav/clamav:1.5.5@sha256:46eb6eaa5c37f92e472b9347090a5bb09f6d2ed57a0fce36af0843ddea98eddd
RUN apk upgrade --no-cache
