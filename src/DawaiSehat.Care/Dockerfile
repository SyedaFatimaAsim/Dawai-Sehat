# Production image for DawaiSehat.Care. Build from the REPOSITORY ROOT (the project references Contracts and ServiceDefaults):
#   docker build -f src/DawaiSehat.Care/Dockerfile -t dawai-care .
# No secrets are baked in: pass settings as environment variables when the container starts.

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
# Copy only the project files first so the restore layer is cached until a package changes.
COPY src/DawaiSehat.Care/DawaiSehat.Care.csproj src/DawaiSehat.Care/
COPY src/DawaiSehat.Contracts/DawaiSehat.Contracts.csproj src/DawaiSehat.Contracts/
COPY src/DawaiSehat.ServiceDefaults/DawaiSehat.ServiceDefaults.csproj src/DawaiSehat.ServiceDefaults/
RUN dotnet restore src/DawaiSehat.Care/DawaiSehat.Care.csproj
COPY src/DawaiSehat.Care/ src/DawaiSehat.Care/
COPY src/DawaiSehat.Contracts/ src/DawaiSehat.Contracts/
COPY src/DawaiSehat.ServiceDefaults/ src/DawaiSehat.ServiceDefaults/
RUN dotnet publish src/DawaiSehat.Care/DawaiSehat.Care.csproj -c Release -o /app/publish --no-restore /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
# tzdata: without it the zone Asia/Karachi cannot be resolved on Linux.
RUN apt-get update && apt-get install -y --no-install-recommends tzdata && rm -rf /var/lib/apt/lists/*
WORKDIR /app
COPY --from=build /app/publish .
ENV ASPNETCORE_URLS=http://+:8080 ASPNETCORE_ENVIRONMENT=Production
EXPOSE 8080
# Run as the non-root user "app" that the .NET base image provides.
USER $APP_UID
ENTRYPOINT ["dotnet", "DawaiSehat.Care.dll"]
