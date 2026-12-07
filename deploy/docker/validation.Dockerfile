# syntax=docker/dockerfile:1

FROM python:3.13-slim-bookworm@sha256:f0fa218d5b06f9b9235024fa061cde2cb141f726de52134471053d2d9b5324a3 AS build

ENV VIRTUAL_ENV=/opt/venv
ENV PATH="/opt/venv/bin:${PATH}"

COPY tools/ci/requirements-validation.txt /tmp/requirements.txt

# Optional corporate CA certificates are supplied as a build secret.
RUN --mount=type=secret,id=corporate_ca \
    set -eu; \
    python -m venv "$VIRTUAL_ENV"; \
    if [ -s /run/secrets/corporate_ca ]; then \
        cat /etc/ssl/certs/ca-certificates.crt \
            /run/secrets/corporate_ca > /tmp/ca-bundle.crt; \
        export PIP_CERT=/tmp/ca-bundle.crt; \
    fi; \
    pip install --disable-pip-version-check \
        --no-cache-dir -r /tmp/requirements.txt; \
    pip check; \
    rm -f /tmp/ca-bundle.crt

FROM python:3.13-slim-bookworm@sha256:f0fa218d5b06f9b9235024fa061cde2cb141f726de52134471053d2d9b5324a3

ENV VIRTUAL_ENV=/opt/venv
ENV PATH="/opt/venv/bin:${PATH}"
ENV PYTHONDONTWRITEBYTECODE=1
ENV PYTHONUNBUFFERED=1

COPY --from=build /opt/venv /opt/venv

WORKDIR /validation

USER 1654:1654

ENTRYPOINT ["python", "-I"]
