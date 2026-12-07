# syntax=docker/dockerfile:1.7

# ------------------------------------------------------------
# Stage 1: Base source image (shared)
# ------------------------------------------------------------
FROM https://microsoft.com/dotnet/sdk:11.0-resolute AS source
WORKDIR /workspace

COPY src/Amiasea.AspNetCore.Host.Api/ ./src/Amiasea.AspNetCore.Host.Api/
COPY Entrypoint.ps1 ./


# ------------------------------------------------------------
# Stage 2: Aspire Debug / Test Image (Target: debug-runtime)
# ------------------------------------------------------------
FROM source AS debug-runtime
ENV Configuration=Debug
ENTRYPOINT ["pwsh", "./Entrypoint.ps1"]


# ------------------------------------------------------------
# Stage 3: Release Build & Deployment Image (Target: release-runtime)
# ------------------------------------------------------------
FROM source AS release-build

ARG CapabilityPackages

RUN dotnet restore src/Amiasea.AspNetCore.Host.Api/Amiasea.AspNetCore.Host.Api.csproj \
        -p:Configuration=Release \
        -p:CapabilityPackages="$CapabilityPackages" \
    && dotnet publish src/Amiasea.AspNetCore.Host.Api/Amiasea.AspNetCore.Host.Api.csproj \
        --configuration Release \
        --no-restore \
        --output /app/publish \
        -p:CapabilityPackages="$CapabilityPackages" \
        -p:DebugType=none \
        -p:DebugSymbols=false \
    && find /app/publish -type f -name "*.pdb" -delete

FROM https://microsoft.com/dotnet/aspnet:11.0-resolute AS release-runtime
WORKDIR /app

COPY --from=release-build /app/publish .

ENTRYPOINT ["dotnet", "Amiasea.AspNetCore.Host.Api.dll"]