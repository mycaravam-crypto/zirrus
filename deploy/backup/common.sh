#!/usr/bin/env bash
# Shared platform compatibility functions for backup and restore.

case "$(uname -s)" in
  MINGW*|MSYS*|CYGWIN*)
    export MSYS_NO_PATHCONV=1
    ;;
esac

backup_python() {
  if command -v python3 >/dev/null 2>&1 &&
     python3 -c 'import json' >/dev/null 2>&1; then
    python3 "$@"
  else
    docker run --rm -i \
      --network none \
      --read-only \
      --cap-drop ALL \
      --security-opt no-new-privileges:true \
      "${ZIRRUS_VALIDATION_IMAGE:-zirrus-validation:local}" \
      "$@"
  fi
}

compose_project() {
  "$@" config --format json |
    backup_python -c \
      'import json,sys; print(json.load(sys.stdin)["name"])'
}

compose_postgres_image() {
  "$@" config --format json |
    backup_python -c \
      'import json,sys; print(json.load(sys.stdin)["services"]["postgres"]["image"])'
}
