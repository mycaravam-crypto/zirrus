#!/usr/bin/env bash
# Build the local validation image with optional corporate CA trust.
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/../.." && pwd)"
cd "$ROOT"

IMAGE="${ZIRRUS_VALIDATION_IMAGE:-zirrus-validation:local}"

args=()

shopt -s nullglob
certs=(deploy/local-certs/*.crt)

if (( ${#certs[@]} > 0 )); then
  CA_BUNDLE="$(mktemp)"
  trap 'rm -f -- "$CA_BUNDLE"' EXIT

  cat "${certs[@]}" > "$CA_BUNDLE"

  args+=(--secret "id=corporate_ca,src=$CA_BUNDLE")

  echo "Using local CA certificates"
else
  echo "Using standard CA certificates"
fi

docker build \
  "${args[@]}" \
  -f deploy/docker/validation.Dockerfile \
  -t "$IMAGE" .

docker run --rm "$IMAGE" \
  -c 'import requests, os; assert os.getuid() != 0; print("Requests:", requests.__version__); print("UID:", os.getuid())'

echo "Validation image ready: $IMAGE"
