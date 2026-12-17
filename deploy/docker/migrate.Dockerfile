# syntax=docker/dockerfile:1
# One-off migration container (ADR 0005): a self-contained EF Core migration bundle.
FROM mcr.microsoft.com/dotnet/sdk:10.0@sha256:1c547a334138af68cb39bc40ac7cb312d805818994691ac7bd4548340947a0fa AS build
WORKDIR /src
COPY global.json Directory.Build.props Directory.Packages.props .editorconfig dotnet-tools.json ./
COPY src/ src/
RUN dotnet tool restore && dotnet restore src/Zirrus.Infrastructure/Zirrus.Infrastructure.csproj --locked-mode
RUN dotnet ef migrations bundle -p src/Zirrus.Infrastructure -s src/Zirrus.Infrastructure \
      --self-contained -r linux-x64 -o /out/efbundle

FROM mcr.microsoft.com/dotnet/runtime-deps:10.0-noble-chiseled@sha256:60f122b04983d628ade272415da828786a987d929162c9e73c7e7baf6a8c2871
WORKDIR /app
COPY --from=build /out/efbundle ./efbundle
# The single-file bundle extracts its native libraries (SkiaSharp, via Zirrus.Infrastructure) at
# startup; the root filesystem is read-only, so extract to the tmpfs Compose mounts at /tmp.
ENV DOTNET_BUNDLE_EXTRACT_BASE_DIR=/tmp
USER app
LABEL org.opencontainers.image.source="https://github.com/mycaravam-crypto/zirrus" \
      org.opencontainers.image.licenses="Apache-2.0" \
      org.opencontainers.image.title="zirrus-migrate"
# Reads the connection string from the mounted secret /run/secrets/ConnectionStrings__Zirrus.
ENTRYPOINT ["/app/efbundle"]
