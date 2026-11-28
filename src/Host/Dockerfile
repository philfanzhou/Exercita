ARG ASPNET_IMAGE=mcr.microsoft.com/dotnet/aspnet:10.0
ARG SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:10.0
FROM ${ASPNET_IMAGE} AS base
WORKDIR /app
EXPOSE 5009

FROM ${SDK_IMAGE} AS build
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

FROM base AS final
WORKDIR /app
COPY --from=build /app/publish .

ENTRYPOINT ["dotnet", "Exercita.Host.dll"]
