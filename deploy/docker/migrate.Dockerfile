# syntax=docker/dockerfile:1
# One-off migration container (ADR 0005): a self-contained EF Core migration bundle.
FROM mcr.microsoft.com/dotnet/sdk:10.0@sha256:cf3f65c82e25016f002204a1940137934f5a368b4fa7084b6b744b08a4832eff AS build
WORKDIR /src
COPY global.json Directory.Build.props Directory.Packages.props .editorconfig dotnet-tools.json ./
COPY src/ src/
RUN dotnet tool restore && dotnet restore src/Zirrus.Infrastructure/Zirrus.Infrastructure.csproj --locked-mode
RUN dotnet ef migrations bundle -p src/Zirrus.Infrastructure -s src/Zirrus.Infrastructure \
      --self-contained -r linux-x64 -o /out/efbundle

FROM mcr.microsoft.com/dotnet/runtime-deps:10.0-noble-chiseled@sha256:94c2820a626d5a8876513635b853b2321eed41db1113aeb561b17abba8541ef6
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
