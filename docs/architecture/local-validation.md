# Local validation without GitHub Actions

## Objective

Execute existing CI authentication and ingestion tests locally,
including on restricted corporate Windows workstations.

## Prerequisites

- Git and Bash (Git Bash on Windows).
- Docker Engine or Docker Desktop with Compose v2.
- A running Zirrus test deployment.
- Access to approved container registries and Python package sources.

Host Python installation, administrator privileges and hosts-file
modification are not required.

## Build and execute

Start the local test deployment using the applicable Compose files.

Build the validation image:

    bash tools/ci/build-validation.sh

Execute the authentication and ingestion tests:

    bash tools/ci/run-local-e2e.sh

The runner returns the exit code of the existing E2E test script.

## Corporate certificate handling

Approved corporate CA certificates may be placed in the ignored
deploy/local-certs/ directory as PEM-encoded .crt files.

The build script supplies these certificates through a temporary
BuildKit secret. Certificates are not copied into the final image.
TLS certificate verification must remain enabled.

## Security boundary

The validation runner is intended exclusively for test deployments.

It shares the web container's network namespace to preserve the
localhost application URL and Docker DNS resolution of Keycloak.

The runner uses:

- A non-root runtime user.
- A read-only root filesystem.
- Dropped Linux capabilities.
- No-new-privileges enforcement.
- CPU, memory and process limits.
- A read-only mount of the CI test scripts.
- No Docker socket or deployment secret mounts.

Network namespace sharing grants access to the networks attached
to the web container. Only trusted test code may be executed.

## Secret initialization

Run the isolated initialization regression suite:

    bash tools/ci/test-init-secrets.sh

Existing secrets are validated for file integrity, credential
consistency and canonical cryptographic key encoding.

Malformed or partially missing secrets are rejected rather than
silently replaced. Restore missing secrets from trusted backups.

The initializer supports its canonical generated credential format.
Externally provisioned credentials require separate validation.

Complete loss of all six secret files cannot currently be
distinguished from fresh provisioning. Do not initialize an existing
deployment after losing its entire secrets directory.

File validation does not establish consistency with credentials
already persisted inside PostgreSQL.

## Troubleshooting

### Shell scripts fail inside Linux containers

Check repository line endings:

    git ls-files --eol '*.sh'

Linux shell scripts must use LF line endings.

### PostgreSQL authentication fails

Check credential consistency and unexpected CR/LF characters
without printing secret values.

Do not regenerate passwords or cryptographic keys as a
troubleshooting measure.

### Host port already allocated

Identify the conflicting container:

    docker ps --filter publish=80

Resolve the conflict without deleting persistent data.

If the web container remains healthy but its configured host
port is unavailable after a binding failure, inspect its port
bindings and recreate only that container.

### Keycloak hostname cannot be resolved on Windows

Use the containerized validation runner instead of modifying
the Windows hosts file.

### Python package installation fails with TLS errors

Verify the approved corporate CA bundle.
Do not disable certificate verification.

## Known limitations

- Repeated E2E runs accumulate synthetic catalogs and assets.
- Dependency versions are pinned; package hashes and dedicated
  vulnerability scanning remain follow-up controls.
- The validation runner does not replace browser-based accessibility,
  performance, recovery or release security gates.
- Local validation results must identify the tested commit,
  environment, test scope and exit status.
