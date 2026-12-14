# Dockerfile for Domovoy.LanDiscovery — mDNS on the home network (Epic 4Q, Ш3 П5). Runs on the host network, listens
# on no port; healthy while its heartbeat file is fresh.

# Base image for runtime
FROM mcr.microsoft.com/dotnet/aspnet:9.0 AS base
USER $APP_UID
WORKDIR /app

# Build stage
FROM mcr.microsoft.com/dotnet/sdk:9.0 AS build
ARG BUILD_CONFIGURATION=Release
WORKDIR /src
# Central package versions live here — must be present before restore so versions stay pinned.
COPY ["Directory.Packages.props", "./"]
COPY ["src/Services/Domovoy.LanDiscovery/Domovoy.LanDiscovery.csproj", "src/Services/Domovoy.LanDiscovery/"]
COPY ["src/Common/Domovoy.Common/Domovoy.Common.csproj", "src/Common/Domovoy.Common/"]
COPY ["src/Common/Domovoy.MessageBus/Domovoy.MessageBus.csproj", "src/Common/Domovoy.MessageBus/"]
COPY ["src/Common/Domovoy.Contracts/Domovoy.Contracts.csproj", "src/Common/Domovoy.Contracts/"]
RUN dotnet restore "./src/Services/Domovoy.LanDiscovery/Domovoy.LanDiscovery.csproj"
COPY . .
WORKDIR "/src/src/Services/Domovoy.LanDiscovery"
RUN dotnet build "./Domovoy.LanDiscovery.csproj" -c $BUILD_CONFIGURATION -o /app/build

# Publish stage
FROM build AS publish
ARG BUILD_CONFIGURATION=Release
# Версия компонента (Эпик 3K) — см. комментарий в src/Gateway/Domovoy.ApiGateway/Dockerfile.
ARG VERSION=0.0.0
ARG INFORMATIONAL_VERSION=0.0.0
RUN dotnet publish "./Domovoy.LanDiscovery.csproj" -c $BUILD_CONFIGURATION -o /app/publish /p:UseAppHost=false /p:Version=$VERSION /p:InformationalVersion=$INFORMATIONAL_VERSION

# Final stage
FROM base AS final
WORKDIR /app
COPY --from=publish /app/publish .
ENTRYPOINT ["dotnet", "Domovoy.LanDiscovery.dll"]
