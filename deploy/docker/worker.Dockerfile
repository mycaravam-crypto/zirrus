# syntax=docker/dockerfile:1
# Zirrus.Worker image (ADR 0011, #10). Base images pinned by digest; Dependabot proposes updates.
FROM mcr.microsoft.com/dotnet/sdk:10.0@sha256:cf3f65c82e25016f002204a1940137934f5a368b4fa7084b6b744b08a4832eff AS build
WORKDIR /src
COPY global.json Directory.Build.props Directory.Packages.props .editorconfig ./
COPY src/ src/
RUN dotnet restore src/Zirrus.Worker/Zirrus.Worker.csproj --locked-mode
# The OpenAPI document is generated and committed during development; skip generation in images.
RUN dotnet publish src/Zirrus.Worker/Zirrus.Worker.csproj -c Release -o /app --no-restore -p:OpenApiGenerateDocuments=false
# Blob store mount point, owned by the non-root user so a fresh named volume inherits it.
RUN mkdir -p /blobs /audit

# Chiseled runtime: no shell or package manager; non-root "app" user (UID 1654).
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled@sha256:9ff147edbb811d8943cef69d05ede5b54f1420e90e3485e2a09150b7ebc0a832
WORKDIR /app
COPY --from=build /app ./
COPY --from=build --chown=1654:1654 /blobs /var/lib/zirrus/blobs
COPY --from=build --chown=1654:1654 /audit /var/lib/zirrus/audit
ENV ASPNETCORE_HTTP_PORTS=8080
USER app
EXPOSE 8080
LABEL org.opencontainers.image.source="https://github.com/mycaravam-crypto/zirrus" \
      org.opencontainers.image.licenses="Apache-2.0" \
      org.opencontainers.image.title="zirrus-worker"
# No shell in the image: the app probes its own readiness endpoint (HostingExtensions).
HEALTHCHECK --interval=10s --timeout=5s --start-period=20s --start-interval=2s --retries=6 CMD ["dotnet", "/app/Zirrus.Worker.dll", "--healthcheck"]
ENTRYPOINT ["dotnet", "/app/Zirrus.Worker.dll"]
