# mcr.microsoft.com/dotnet/sdk:10.0
FROM mcr.microsoft.com/dotnet/sdk:10.0@sha256:aff8e56307cc2389d1b07d60a2d9512402361d445be6e24630e1edf89ae50bcd AS build
WORKDIR /src

# Copy the manifests and restore as a distinct layer, so the cache survives a source-only change.
#
# The two props files are not optional here. Central package management keeps every package version in
# Directory.Packages.props, and the shared MSBuild settings — TargetFramework among them — live in
# Directory.Build.props. Restoring with only the .csproj present gives NETSDK1013 ("The TargetFramework
# value '' was not recognized"), which is what broke the Decaf image on the 3.18.0 release.
#
# The lock file rides in the same layer as the .csproj: locked mode needs it beside the project it
# restores, and a restore that finds no lock file fails rather than generating one (NU1004).
#
# BarakoCMS.Abstractions comes first because core references it. A ProjectReference the restore
# cannot find fails the whole restore, so the manifest layer has to hold both projects.
COPY ["Directory.Build.props", "Directory.Packages.props", "./"]
COPY ["BarakoCMS.Abstractions/BarakoCMS.Abstractions.csproj", "BarakoCMS.Abstractions/packages.lock.json", "BarakoCMS.Abstractions/"]
COPY ["barakoCMS/barakoCMS.csproj", "barakoCMS/packages.lock.json", "barakoCMS/"]
RUN dotnet restore "barakoCMS/barakoCMS.csproj" --locked-mode

# Copy everything else and build
COPY . .
WORKDIR "/src/barakoCMS"
RUN dotnet build "barakoCMS.csproj" -c Release -o /app/build

FROM build AS publish
RUN dotnet publish "barakoCMS.csproj" -c Release -o /app/publish /p:UseAppHost=false
# Passkeys use Fido2 (MIT), which brings NSec.Cryptography (MIT) and the native libsodium (ISC). Their
# notices travel with the binary under /app/licenses. One match each, so a version bump cannot copy nothing.
RUN set -- /root/.nuget/packages/nsec.cryptography/*/LICENSE /root/.nuget/packages/nsec.cryptography/*/NOTICE /root/.nuget/packages/libsodium/*/LICENSE \
    && test "$#" -eq 3 && test -f "$1" && test -f "$2" && test -f "$3" \
    && mkdir -p /app/publish/licenses \
    && cp "$1" /app/publish/licenses/NSec-LICENSE.txt \
    && cp "$2" /app/publish/licenses/NSec-NOTICE.txt \
    && cp "$3" /app/publish/licenses/libsodium-LICENSE.txt

# mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled-extra
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled-extra@sha256:ec3eec864c197dc642d95cb0c5439cf4c8b8b2d12a1de3d93438580f3dace63e AS final
WORKDIR /app
COPY --from=publish /app/publish .
EXPOSE 8080
ENV ASPNETCORE_URLS=http://+:8080

# 1 MB GC regions instead of the 4 MB default. Measured in CI with three starts each (#1660): resident
# memory at rest fell 7.6 MB on arm64 and 3.4 MB on amd64. GCConserveMemory, TieredPGO off and
# non-concurrent GC each moved it by about 1 MB or less, so they are not set.
ENV DOTNET_GCRegionSize=0x100000

# The commit this image was built from, served back on /health/build. Same reasoning as
# Dockerfile.suite: .git is in .dockerignore, so it has to be passed in.
ARG BARAKO_BUILD_SHA=""
ENV BARAKO_BUILD_SHA=$BARAKO_BUILD_SHA

# Non-root. The base image ships app as uid 1654 for this, and nothing here needs privilege: 8080 is
# above 1024 so an unprivileged user can bind it, and the app writes nothing to the container
# filesystem at runtime. Uploads go to the Files module's configured store.
#
# No compose file in this repository mounts a host path into the API, so nothing shipped breaks. The
# caveat is for anyone who adds one: a directory owned by root is not writable by uid 1654, and that
# fails at the mount rather than here.
USER app

ENTRYPOINT ["dotnet", "barakoCMS.dll"]
