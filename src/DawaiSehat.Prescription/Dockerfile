# Production image for DawaiSehat.Prescription. Build from the REPOSITORY ROOT (the project references ServiceDefaults):
#   docker build -f src/DawaiSehat.Prescription/Dockerfile -t dawai-prescription .
# No secrets are baked in: pass settings as environment variables when the container starts.

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
# Copy only the project files first so the restore layer is cached until a package changes.
COPY src/DawaiSehat.Prescription/DawaiSehat.Prescription.csproj src/DawaiSehat.Prescription/
COPY src/DawaiSehat.ServiceDefaults/DawaiSehat.ServiceDefaults.csproj src/DawaiSehat.ServiceDefaults/
RUN dotnet restore src/DawaiSehat.Prescription/DawaiSehat.Prescription.csproj
COPY src/DawaiSehat.Prescription/ src/DawaiSehat.Prescription/
COPY src/DawaiSehat.ServiceDefaults/ src/DawaiSehat.ServiceDefaults/
RUN dotnet publish src/DawaiSehat.Prescription/DawaiSehat.Prescription.csproj -c Release -o /app/publish --no-restore /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
# tzdata: without it the zone Asia/Karachi cannot be resolved on Linux.
RUN apt-get update && apt-get install -y --no-install-recommends tzdata && rm -rf /var/lib/apt/lists/*
WORKDIR /app
COPY --from=build /app/publish .
ENV ASPNETCORE_URLS=http://+:8080 ASPNETCORE_ENVIRONMENT=Production
EXPOSE 8080
# Run as the non-root user "app" that the .NET base image provides.
USER $APP_UID
ENTRYPOINT ["dotnet", "DawaiSehat.Prescription.dll"]
