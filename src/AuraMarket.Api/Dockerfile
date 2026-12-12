FROM mcr.microsoft.com/dotnet/sdk:9.0 AS build
WORKDIR /src

COPY AuraMarket.sln ./
COPY src/AuraMarket.Contracts/AuraMarket.Contracts.csproj src/AuraMarket.Contracts/
COPY src/AuraMarket.Governance/AuraMarket.Governance.csproj src/AuraMarket.Governance/
COPY src/AuraMarket.Ingestion/AuraMarket.Ingestion.csproj src/AuraMarket.Ingestion/
COPY src/AuraMarket.Retrieval/AuraMarket.Retrieval.csproj src/AuraMarket.Retrieval/
COPY src/AuraMarket.Infrastructure/AuraMarket.Infrastructure.csproj src/AuraMarket.Infrastructure/
COPY src/AuraMarket.Api/AuraMarket.Api.csproj src/AuraMarket.Api/

RUN dotnet restore src/AuraMarket.Api/AuraMarket.Api.csproj

COPY src/ src/
RUN dotnet publish src/AuraMarket.Api/AuraMarket.Api.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:9.0 AS runtime
WORKDIR /app
COPY --from=build /app/publish .

ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080

ENTRYPOINT ["dotnet", "AuraMarket.Api.dll"]
