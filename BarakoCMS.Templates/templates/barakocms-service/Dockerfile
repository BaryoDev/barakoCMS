# mcr.microsoft.com/dotnet/sdk:10.0
FROM mcr.microsoft.com/dotnet/sdk:10.0@sha256:8c6edfb26c85153f236d26efebd9ad349aec403583f343f201ee67838b23658d AS build
WORKDIR /src

# Restore as its own layer, so a source-only change reuses it.
COPY ["Directory.Build.props", "Directory.Packages.props", "./"]
COPY ["src/MyBarakoService/MyBarakoService.csproj", "src/MyBarakoService/"]
RUN dotnet restore "src/MyBarakoService/MyBarakoService.csproj"

COPY src/MyBarakoService src/MyBarakoService
RUN dotnet publish "src/MyBarakoService/MyBarakoService.csproj" -c Release -o /app --no-restore /p:UseAppHost=false

# mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled-extra
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled-extra@sha256:c8dd08a50d8ffd19bd8da72edee05a7ac15b486a5b1869cf46fdb370bf1fbc76 AS final
WORKDIR /app
COPY --from=build /app .
EXPOSE 8080
ENV ASPNETCORE_URLS=http://+:8080
# The image runs as the non-root user 1654 by default; compose sets it too.
ENTRYPOINT ["dotnet", "MyBarakoService.dll"]
