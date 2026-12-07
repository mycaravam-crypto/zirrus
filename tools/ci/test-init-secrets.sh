#!/usr/bin/env bash
# Regression tests for secret initialization.
# Uses isolated temporary files; never touches deployment secrets.
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/../.." && pwd)"
TEST_DIR="$(mktemp -d)"
trap 'rm -rf -- "$TEST_DIR"' EXIT

cp "$ROOT/deploy/init-secrets.sh" "$TEST_DIR/"

SECRETS="$TEST_DIR/secrets"
SCRIPT="$TEST_DIR/init-secrets.sh"

passed=0

pass() {
  printf 'PASS: %s\n' "$1"
  passed=$((passed + 1))
}

fail() {
  printf 'FAIL: %s\n' "$1" >&2
  exit 1
}

initialize() {
  bash "$SCRIPT" > /dev/null
}

expect_rejection() {
  local scenario="$1"
  local expected="$2"
  local output

  if output="$(bash "$SCRIPT" 2>&1)"; then
    fail "$scenario unexpectedly accepted"
  fi

  if ! grep -Fq "$expected" <<< "$output"; then
    fail "$scenario returned unexpected diagnostic"
  fi

  pass "$scenario"
}

assert_preserved() {
  local file

  for file in "$TEST_DIR"/snapshot/*; do
    cmp -s "$file" "$SECRETS/$(basename "$file")" \
      || fail "Secret modified: $(basename "$file")"
  done
}

# T01: Fresh initialization.
initialize

files=(
  postgres_password
  zirrus_db_connection
  app_db_password
  zirrus_app_db_connection
  audit_digest_key
  dataprotection_key
)

for name in "${files[@]}"; do
  file="$SECRETS/$name"

  [[ -s "$file" ]] || fail "$name empty or missing"

  if grep -q $'\r' "$file"; then
    fail "$name contains CR"
  fi

  [[ "$(wc -l < "$file")" -eq 0 ]] \
    || fail "$name contains LF"

  pass "$name generated without CR/LF"
done

cp -r "$SECRETS" "$TEST_DIR/snapshot"

# T02: Malformed existing files.
for name in "${files[@]}"; do
  file="$SECRETS/$name"

  for scenario in empty CR LF CRLF; do
    case "$scenario" in
      empty) printf '' > "$file" ;;
      CR)    printf 'test\r' > "$file" ;;
      LF)    printf 'test\n' > "$file" ;;
      CRLF)  printf 'test\r\n' > "$file" ;;
    esac

    cp "$file" "$TEST_DIR/before"

    if [[ "$scenario" = empty ]]; then
      expected="Invalid or empty secret file"
    else
      expected="Secret contains CR or LF"
    fi

    expect_rejection "$name / $scenario" "$expected"

    cmp -s "$file" "$TEST_DIR/before" \
      || fail "$name modified"

    cp "$TEST_DIR/snapshot/$name" "$file"
    assert_preserved
  done
done

# T03: Inconsistent connection strings.
for name in zirrus_db_connection zirrus_app_db_connection; do
  file="$SECRETS/$name"

  printf 'invalid-connection-string' > "$file"
  cp "$file" "$TEST_DIR/before"

  expect_rejection "$name mismatch" \
    "Inconsistent database credentials"

  cmp -s "$file" "$TEST_DIR/before" \
    || fail "$name modified"

  cp "$TEST_DIR/snapshot/$name" "$file"
  assert_preserved
done

# T04: Unsupported password characters.
for name in postgres_password app_db_password; do
  file="$SECRETS/$name"

  for value in 'test;password' 'test"password' \
    "test'password" 'test password' 'test=password'; do

    printf '%s' "$value" > "$file"
    cp "$file" "$TEST_DIR/before"

    expect_rejection "$name unsupported characters" \
      "Unsupported password characters"

    cmp -s "$file" "$TEST_DIR/before" \
      || fail "$name modified"

    cp "$TEST_DIR/snapshot/$name" "$file"
    assert_preserved
  done
done

# T05: Invalid cryptographic keys.
for name in audit_digest_key dataprotection_key; do
  file="$SECRETS/$name"

  for scenario in invalid-base64 128-bit 512-bit non-canonical; do
    case "$scenario" in
      invalid-base64)
        printf 'invalid!base64' > "$file" ;;
      128-bit)
        openssl rand -base64 16 | tr -d '\r\n' > "$file" ;;
      512-bit)
        openssl rand -base64 64 | tr -d '\r\n' > "$file" ;;
      non-canonical)
        printf '%042dB=' 0 | tr '0' 'A' > "$file" ;;
    esac

    cp "$file" "$TEST_DIR/before"

    if [[ "$scenario" = non-canonical ]]; then
      expected="Non-canonical Base64 key"
    else
      expected="Invalid Base64 key format"
    fi

    expect_rejection "$name / $scenario" "$expected"

    cmp -s "$file" "$TEST_DIR/before" \
      || fail "$name modified"

    cp "$TEST_DIR/snapshot/$name" "$file"
    assert_preserved
  done
done

# T06: Missing secrets must not be regenerated.
for name in "${files[@]}"; do
  file="$SECRETS/$name"

  rm -- "$file"

  case "$name" in
    postgres_password|app_db_password)
      expected="Missing password file" ;;
    *)
      expected="Incomplete secret configuration" ;;
  esac

  expect_rejection "$name missing" "$expected"

  [[ ! -e "$file" ]] || fail "$name regenerated"

  cp "$TEST_DIR/snapshot/$name" "$file"
  assert_preserved
done

# T07: Repeated initialization preserves existing secrets.
for iteration in 1 2 3; do
  initialize
  assert_preserved
  pass "Idempotency iteration $iteration"
done

printf '\nAll %d secret initialization tests passed.\n' "$passed"
