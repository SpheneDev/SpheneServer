# syntax=docker/dockerfile:1
# All-in-one multi-target build for the Sphene server stack.
# One shared build stage compiles Sphene.API + SpheneShared a single time;
# every service publish then reuses those outputs instead of recompiling.
# Build a single image:  docker build --target server -t sphene-server .
# Targets: server | authservice | services | staticfilesserver

# ================= BUILD =================
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build

# restore layer - csproj files only so the layer cache survives
# source changes; the NuGet cache mount persists packages across builds
COPY SpheneAPI/SpheneAPI/Sphene.API.csproj /SpheneAPI/SpheneAPI/
COPY server/SpheneServer/SpheneShared/SpheneShared.csproj /server/SpheneServer/SpheneShared/
COPY server/SpheneServer/SpheneServer/SpheneServer.csproj /server/SpheneServer/SpheneServer/
COPY server/SpheneServer/SpheneAuthService/SpheneAuthService.csproj /server/SpheneServer/SpheneAuthService/
COPY server/SpheneServer/SpheneServices/SpheneServices.csproj /server/SpheneServer/SpheneServices/
COPY server/SpheneServer/SpheneStaticFilesServer/SpheneStaticFilesServer.csproj /server/SpheneServer/SpheneStaticFilesServer/

RUN --mount=type=cache,id=sphene-nuget,target=/root/.nuget/packages \
    dotnet restore /server/SpheneServer/SpheneServer/SpheneServer.csproj -r linux-x64 && \
    dotnet restore /server/SpheneServer/SpheneAuthService/SpheneAuthService.csproj -r linux-x64 && \
    dotnet restore /server/SpheneServer/SpheneServices/SpheneServices.csproj -r linux-x64 && \
    dotnet restore /server/SpheneServer/SpheneStaticFilesServer/SpheneStaticFilesServer.csproj -r linux-x64

# shared layer - cached until Sphene.API / SpheneShared sources (or the
# .editorconfig) actually change; the compiled outputs live in this layer
COPY server/SpheneServer/.editorconfig /server/SpheneServer/.editorconfig
COPY SpheneAPI /SpheneAPI
COPY server/SpheneServer/SpheneShared /server/SpheneServer/SpheneShared
COPY server/Docker/build/verify-nuget-cache.sh /verify-nuget-cache.sh

RUN --mount=type=cache,id=sphene-nuget,target=/root/.nuget/packages \
    sh /verify-nuget-cache.sh && \
    dotnet build /server/SpheneServer/SpheneShared/SpheneShared.csproj \
      -c Release --no-restore

# service layer - only these invalidate on service code changes; the
# publishes find the shared projects already built above and skip them
COPY server/SpheneServer/SpheneServer /server/SpheneServer/SpheneServer
COPY server/SpheneServer/SpheneAuthService /server/SpheneServer/SpheneAuthService
COPY server/SpheneServer/SpheneServices /server/SpheneServer/SpheneServices
COPY server/SpheneServer/SpheneStaticFilesServer /server/SpheneServer/SpheneStaticFilesServer

RUN --mount=type=cache,id=sphene-nuget,target=/root/.nuget/packages \
    sh /verify-nuget-cache.sh && \
    dotnet publish /server/SpheneServer/SpheneServer/SpheneServer.csproj \
      -c Release -r linux-x64 --self-contained false --no-restore -o /out/server && \
    dotnet publish /server/SpheneServer/SpheneAuthService/SpheneAuthService.csproj \
      -c Release -r linux-x64 --self-contained false --no-restore -o /out/auth && \
    dotnet publish /server/SpheneServer/SpheneServices/SpheneServices.csproj \
      -c Release -r linux-x64 --self-contained false --no-restore -o /out/services && \
    dotnet publish /server/SpheneServer/SpheneStaticFilesServer/SpheneStaticFilesServer.csproj \
      -c Release -r linux-x64 --self-contained false --no-restore -o /out/staticfiles

# ================= RUNTIME =================
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS server
WORKDIR /opt/SpheneServer
COPY --from=build /out/server .
USER app
ENTRYPOINT ["dotnet", "SpheneServer.dll"]

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS authservice
WORKDIR /opt/SpheneAuthService
COPY --from=build /out/auth .
USER app
ENTRYPOINT ["dotnet", "SpheneAuthService.dll"]

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS services
WORKDIR /opt/SpheneServices
COPY --from=build /out/services .
USER app
ENTRYPOINT ["dotnet", "SpheneServices.dll"]

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS staticfilesserver
WORKDIR /opt/SpheneStaticFilesServer
COPY --from=build /out/staticfiles .
USER app
ENTRYPOINT ["dotnet", "SpheneStaticFilesServer.dll"]
