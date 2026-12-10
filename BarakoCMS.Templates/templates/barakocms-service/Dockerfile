# mcr.microsoft.com/dotnet/sdk:10.0
FROM mcr.microsoft.com/dotnet/sdk:10.0@sha256:aff8e56307cc2389d1b07d60a2d9512402361d445be6e24630e1edf89ae50bcd AS build
WORKDIR /src

# Restore as its own layer, so a source-only change reuses it.
COPY ["Directory.Build.props", "Directory.Packages.props", "./"]
COPY ["src/MyBarakoService/MyBarakoService.csproj", "src/MyBarakoService/"]
RUN dotnet restore "src/MyBarakoService/MyBarakoService.csproj"

COPY src/MyBarakoService src/MyBarakoService
RUN dotnet publish "src/MyBarakoService/MyBarakoService.csproj" -c Release -o /app --no-restore /p:UseAppHost=false

# mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled-extra
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled-extra@sha256:ec3eec864c197dc642d95cb0c5439cf4c8b8b2d12a1de3d93438580f3dace63e AS final
WORKDIR /app
COPY --from=build /app .
EXPOSE 8080
ENV ASPNETCORE_URLS=http://+:8080
# The image runs as the non-root user 1654 by default; compose sets it too.
ENTRYPOINT ["dotnet", "MyBarakoService.dll"]
