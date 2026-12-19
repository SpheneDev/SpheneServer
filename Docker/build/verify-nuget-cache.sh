#!/bin/sh
# Verifies that every package resolved in any project.assets.json actually
# exists in the (mounted) NuGet cache. The restore layer of the Docker build
# is cached independently from the cache mount, so BuildKit cache eviction
# can leave assets referencing packages that are no longer on disk - which
# makes later --no-restore steps fail with NETSDK1064.
# If anything is missing, a forced restore repopulates only the gaps.
set -e

CACHE_ROOT="${1:-/root/.nuget/packages}"

missing=""
for f in $(find /server /SpheneAPI -name project.assets.json 2>/dev/null); do
    for p in $(grep -o '"path": *"[^"]*"' "$f" | cut -d'"' -f4 | grep -v '\.\.'); do
        pkg_id="${p%%/*}"
        pkg_ver="${p##*/}"
        if [ ! -f "$CACHE_ROOT/$p/$pkg_id.$pkg_ver.nupkg" ]; then
            missing="$missing $p"
        fi
    done
done

missing=$(echo "$missing" | tr ' ' '\n' | sort -u | tr '\n' ' ' | sed 's/^ *//;s/ *$//')
if [ -z "$missing" ]; then
    exit 0
fi

echo "NuGet cache mount is incomplete, missing:$missing"
echo "Re-restoring to repopulate the cache..."
dotnet restore /server/SpheneServer/SpheneServer/SpheneServer.csproj -r linux-x64 --force
dotnet restore /server/SpheneServer/SpheneAuthService/SpheneAuthService.csproj -r linux-x64 --force
dotnet restore /server/SpheneServer/SpheneServices/SpheneServices.csproj -r linux-x64 --force
dotnet restore /server/SpheneServer/SpheneStaticFilesServer/SpheneStaticFilesServer.csproj -r linux-x64 --force
