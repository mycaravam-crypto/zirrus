#!/usr/bin/env bash
# Creates the Docker secret files for deploy/compose.yaml. Existing files are kept.
# The files live in deploy/secrets/ (git-ignored) with mode 600.
set -euo pipefail
cd "$(dirname "$0")"
mkdir -p secrets
chmod 700 secrets
# Reject malformed existing secrets without modifying their contents.
validate_existing_secret() {
  local file="$1"

  [[ -e "$file" ]] || return 0

  if [[ ! -f "$file" || ! -s "$file" ]]; then
    echo "ERROR: Invalid or empty secret file: $file" >&2
    return 1
  fi

  if grep -q $'\r' "$file" || [[ "$(wc -l < "$file")" -ne 0 ]]; then
    echo "ERROR: Secret contains CR or LF characters: $file" >&2
    return 1
  fi
  return 0
}

for secret in \
  postgres_password \
  zirrus_db_connection \
  app_db_password \
  zirrus_app_db_connection \
  audit_digest_key \
  dataprotection_key
do
  validate_existing_secret "secrets/$secret"
done
# Validate existing database credential pairs.
validate_credentials() {
  local password_file="$1"
  local connection_file="$2"
  local username="$3"

  if [[ ! -e "$connection_file" ]]; then
    return 0
  fi

  if [[ ! -e "$password_file" ]]; then
    echo "ERROR: Missing password file: $password_file" >&2
    return 1
  fi

  local expected
  expected="Host=postgres;Database=zirrus;Username=$username;Password=$(cat "$password_file")"

  if ! printf '%s' "$expected" | cmp -s - "$connection_file"; then
    echo "ERROR: Inconsistent database credentials: $connection_file" >&2
    return 1
  fi

  return 0
}

# Validate passwords against the format used by the local generator.
# This prevents unescaped connection-string delimiters.
validate_password() {
  local file="$1"
  local password

  [[ -e "$file" ]] || return 0

  password="$(cat "$file")"

  if [[ ! "$password" =~ ^[A-Za-z0-9]+$ ]]; then
    echo "ERROR: Unsupported password characters: $file" >&2
    return 1
  fi

  if ! printf '%s' "$password" | cmp -s - "$file"; then
    echo "ERROR: Invalid password file encoding: $file" >&2
    return 1
  fi

  return 0
}

validate_password secrets/postgres_password
validate_password secrets/app_db_password

validate_credentials \
  secrets/postgres_password \
  secrets/zirrus_db_connection \
  zirrus

validate_credentials \
  secrets/app_db_password \
  secrets/zirrus_app_db_connection \
  zirrus_app
# Validate existing 256-bit Base64-encoded cryptographic keys.
validate_crypto_key() {
  local file="$1"
  local encoded
  local decoded_length

  [[ -e "$file" ]] || return 0

  encoded="$(cat "$file")"

  if [[ ! "$encoded" =~ ^[A-Za-z0-9+/]{43}=$ ]]; then
    echo "ERROR: Invalid Base64 key format: $file" >&2
    return 1
  fi

  if ! decoded_length="$(openssl base64 -d -A \
    < "$file" | wc -c)"; then
    echo "ERROR: Cannot decode cryptographic key: $file" >&2
    return 1
  fi

  if [[ "$decoded_length" -ne 32 ]]; then
    echo "ERROR: Invalid cryptographic key length: $file" >&2
    return 1
  fi

  if ! openssl base64 -d -A < "$file" \
    | openssl base64 -A \
    | cmp -s - "$file"; then
    echo "ERROR: Non-canonical Base64 key: $file" >&2
    return 1
  fi

  return 0
}

validate_crypto_key secrets/audit_digest_key
validate_crypto_key secrets/dataprotection_key

# Prevent accidental regeneration of missing secrets.
secret_count=0

for secret in \
  postgres_password \
  zirrus_db_connection \
  app_db_password \
  zirrus_app_db_connection \
  audit_digest_key \
  dataprotection_key
do
  if [[ -e "secrets/$secret" ]]; then
    secret_count=$((secret_count + 1))
  fi
done

if [[ "$secret_count" -ne 0 && "$secret_count" -ne 6 ]]; then
  echo "ERROR: Incomplete secret configuration." >&2
  echo "Restore missing secrets from a trusted backup." >&2
  exit 1
fi

if [[ ! -s secrets/postgres_password ]]; then
  (umask 077; openssl rand -base64 33 | tr -d '\r\n/+=' > secrets/postgres_password)
fi
if [[ ! -s secrets/zirrus_db_connection ]]; then
  (umask 077; printf 'Host=postgres;Database=zirrus;Username=zirrus;Password=%s' "$(cat secrets/postgres_password)" > secrets/zirrus_db_connection)
fi
if [[ ! -s secrets/app_db_password ]]; then
  # The API and worker connect as zirrus_app (no DDL; insert-only on the audit tables, Q10).
  (umask 077; openssl rand -base64 33 | tr -d '\r\n/+=' > secrets/app_db_password)
fi
if [[ ! -s secrets/zirrus_app_db_connection ]]; then
  (umask 077; printf 'Host=postgres;Database=zirrus;Username=zirrus_app;Password=%s' "$(cat secrets/app_db_password)" > secrets/zirrus_app_db_connection)
fi
if [[ ! -s secrets/audit_digest_key ]]; then
  # 256-bit HMAC key that signs the audit digests (security.md, Q10). Keep a copy off-host to verify them.
  (umask 077; openssl rand -base64 32 | tr -d '\r\n' > secrets/audit_digest_key)
fi
if [[ ! -s secrets/dataprotection_key ]]; then
  # 256-bit key that encrypts the Data Protection key ring at rest (security.md).
  (umask 077; openssl rand -base64 32 | tr -d '\r\n' > secrets/dataprotection_key)
fi
# The containers run as non-root users; secret files must be readable inside them.
chmod 644 secrets/postgres_password secrets/zirrus_db_connection secrets/dataprotection_key \
  secrets/app_db_password secrets/zirrus_app_db_connection secrets/audit_digest_key
echo "secrets ready in deploy/secrets/"
