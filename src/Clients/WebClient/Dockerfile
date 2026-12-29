# Build stage
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY AsyncFileProcessing.sln ./
COPY src/Clients/WebClient/WebClient.csproj src/Clients/WebClient/

RUN dotnet restore src/Clients/WebClient/WebClient.csproj

COPY src/Clients/WebClient/ src/Clients/WebClient/

RUN dotnet publish src/Clients/WebClient/WebClient.csproj -c Release -o /app/publish --no-restore

# Runtime stage
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app

RUN apt-get update && apt-get install -y --no-install-recommends curl \
    && rm -rf /var/lib/apt/lists/*

COPY --from=build /app/publish .

ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080

ENTRYPOINT ["dotnet", "WebClient.dll"]
