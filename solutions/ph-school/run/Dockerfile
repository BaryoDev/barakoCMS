# Built from the repository root by docker-compose.yml in this folder.
# mcr.microsoft.com/dotnet/sdk:10.0
FROM mcr.microsoft.com/dotnet/sdk:10.0@sha256:aff8e56307cc2389d1b07d60a2d9512402361d445be6e24630e1edf89ae50bcd AS build
WORKDIR /src
COPY . .
# That project has no package of its own. Its lock file names a trimming tool that comes with the SDK,
# whose version and hash differ from one SDK to the next, so it fails here. Every other one is held to.
RUN rm solutions/ph-school/src/PhSchool.Rules/packages.lock.json
RUN dotnet publish solutions/ph-school/run/PhSchool.Run/PhSchool.Run.csproj -c Release -o /app/publish /p:UseAppHost=false /p:RestoreLockedMode=true

# mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled-extra
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled-extra@sha256:d423e62cc92855b5bfcd0ddde7d03d11731d5e689ec82f7e93a1756302a400a8
WORKDIR /app
COPY --from=build /app/publish .
EXPOSE 8080
ENV ASPNETCORE_URLS=http://+:8080
USER app
ENTRYPOINT ["dotnet", "PhSchool.Run.dll"]
