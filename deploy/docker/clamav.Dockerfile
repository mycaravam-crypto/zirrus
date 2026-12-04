# syntax=docker/dockerfile:1
# Preserve the upstream ClamAV entrypoint and signature handling; patch Alpine packages at build time.
FROM clamav/clamav:1.5.5@sha256:cc5dfc094ba3afcec914ce00a860e9263d24ac6625131fc69c943cdd2bae5f56
RUN apk upgrade --no-cache
