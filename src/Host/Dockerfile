ARG ASPNET_IMAGE=mcr.microsoft.com/dotnet/aspnet:10.0
ARG SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:10.0
FROM ${ASPNET_IMAGE} AS base
# Kestrel listens on 5009 explicitly. Clear the runtime image's default port.
ENV ASPNETCORE_HTTP_PORTS=""
WORKDIR /app
EXPOSE 5009

FROM --platform=$BUILDPLATFORM ${SDK_IMAGE} AS build
ARG BUILD_CONFIGURATION=Release
WORKDIR /src

COPY src/Database/Exercita.Database.csproj src/Database/
COPY src/Domain/Exercita.Domain.csproj src/Domain/
COPY src/Service/Exercita.Service.csproj src/Service/
COPY src/Host/Exercita.Host.csproj src/Host/
COPY src/Exercita.Consul/Exercita.Consul.csproj src/Exercita.Consul/

RUN dotnet restore "src/Host/Exercita.Host.csproj"

COPY src src

RUN dotnet publish "src/Host/Exercita.Host.csproj" -c $BUILD_CONFIGURATION -o /app/publish /p:UseAppHost=false --no-restore

FROM node:26-bookworm-slim AS renderer
WORKDIR /renderer
COPY src/Host/renderer/package*.json ./
RUN npm ci --omit=dev

FROM base AS final
USER root
COPY --from=renderer /usr/local/bin/node /usr/local/bin/node
COPY --from=renderer /renderer/node_modules /app/renderer/node_modules
COPY --from=renderer /renderer/package.json /app/renderer/package.json
COPY --from=renderer /renderer/package-lock.json /app/renderer/package-lock.json
ENV PLAYWRIGHT_BROWSERS_PATH=/opt/worksheet-browsers
# Node 26 links libatomic, which the .NET runtime image does not ship.
RUN apt-get update && apt-get install -y --no-install-recommends libatomic1 \
    && node /app/renderer/node_modules/playwright-core/cli.js install --with-deps chromium --only-shell \
    && apt-get update && apt-get install -y --no-install-recommends fonts-noto-cjk fonts-noto-core \
    && rm -rf /var/lib/apt/lists/*
WORKDIR /app
COPY --from=build /app/publish .
# Renderer scripts change independently of Chromium and the .NET publish output, so they stay
# in the last layer to keep the browser install cached across such edits.
COPY src/Host/renderer/*.cjs /app/renderer/
COPY src/Host/Review/manifest.json src/Host/Review/SKILL.md /app/Review/

ENTRYPOINT ["dotnet", "Exercita.Host.dll"]
