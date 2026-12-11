# syntax=docker/dockerfile:1
# Zirrus.Renderer image (W4): the isolated parser service. No secrets, volumes or outbound network.
FROM mcr.microsoft.com/dotnet/sdk:10.0@sha256:aff8e56307cc2389d1b07d60a2d9512402361d445be6e24630e1edf89ae50bcd AS build
WORKDIR /src
COPY global.json Directory.Build.props Directory.Packages.props .editorconfig ./
COPY src/ src/
RUN dotnet restore src/Zirrus.Renderer/Zirrus.Renderer.csproj --locked-mode
RUN dotnet publish src/Zirrus.Renderer/Zirrus.Renderer.csproj -c Release -o /app --no-restore -p:OpenApiGenerateDocuments=false

# Chiseled runtime: no shell or package manager; non-root "app" user (UID 1654).
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled@sha256:2721816bf06e13da5a162a9e3ee759ae475697f75730e25cca647976034896e0
WORKDIR /app
COPY --from=build /app ./
ENV ASPNETCORE_HTTP_PORTS=8080
USER app
EXPOSE 8080
LABEL org.opencontainers.image.source="https://github.com/mycaravam-crypto/zirrus" \
      org.opencontainers.image.licenses="Apache-2.0" \
      org.opencontainers.image.title="zirrus-renderer"
HEALTHCHECK --interval=10s --timeout=5s --start-period=20s --start-interval=2s --retries=6 CMD ["dotnet", "/app/Zirrus.Renderer.dll", "--healthcheck"]
ENTRYPOINT ["dotnet", "/app/Zirrus.Renderer.dll"]
