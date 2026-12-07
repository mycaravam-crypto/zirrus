#!/usr/bin/env bash
# Execute the existing authentication and ingestion tests
# without host Python or hosts-file modifications.
# Requires a running local Zirrus test deployment.
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/../.." && pwd)"

IMAGE="${ZIRRUS_VALIDATION_IMAGE:-zirrus-validation:local}"
WEB_CONTAINER="${ZIRRUS_WEB_CONTAINER:-zirrus-web-1}"

if [[ "$(docker inspect \
  --format '{{.State.Running}}' "$WEB_CONTAINER" 2>/dev/null)" != true ]]; then
  echo "ERROR: Web container is not running." >&2
  exit 1
fi

if ! docker image inspect "$IMAGE" > /dev/null 2>&1; then
  echo "ERROR: Validation image not available: $IMAGE" >&2
  exit 1
fi

# Use a native Windows path when running through Git Bash.
case "$(uname -s)" in
  MINGW*|MSYS*|CYGWIN*)
    ROOT="$(cd "$ROOT" && pwd -W)"
    export MSYS_NO_PATHCONV=1
    ;;
esac

echo "Running Zirrus authentication and ingestion tests"
echo "Validation image: $IMAGE"
echo "Web container: $WEB_CONTAINER"

docker run --rm \
  --network "container:$WEB_CONTAINER" \
  --read-only \
  --cap-drop ALL \
  --security-opt no-new-privileges:true \
  --memory 256m \
  --cpus 1 \
  --pids-limit 64 \
  --tmpfs /tmp \
  --mount "type=bind,source=$ROOT/tools/ci,target=/validation,readonly" \
  "$IMAGE" \
  /validation/e2e-auth.py
