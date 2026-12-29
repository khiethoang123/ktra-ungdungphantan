# Build stage
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY AsyncFileProcessing.sln ./
COPY src/BuildingBlocks/AsyncFileProcessing.Shared/AsyncFileProcessing.Shared.csproj src/BuildingBlocks/AsyncFileProcessing.Shared/
COPY src/Services/ProcessingWorker/ProcessingWorker.csproj src/Services/ProcessingWorker/

RUN dotnet restore src/Services/ProcessingWorker/ProcessingWorker.csproj

COPY src/BuildingBlocks/AsyncFileProcessing.Shared/ src/BuildingBlocks/AsyncFileProcessing.Shared/
COPY src/Services/ProcessingWorker/ src/Services/ProcessingWorker/

RUN dotnet publish src/Services/ProcessingWorker/ProcessingWorker.csproj -c Release -o /app/publish --no-restore

# Runtime stage
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app

RUN apt-get update && apt-get install -y --no-install-recommends curl \
    && rm -rf /var/lib/apt/lists/* \
    && mkdir -p /data/storage/uploads /data/storage/results

COPY --from=build /app/publish .

ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080

ENTRYPOINT ["dotnet", "ProcessingWorker.dll"]
