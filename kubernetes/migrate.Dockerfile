# The image that migrate.yaml runs: updates the database schema. Build from the repository root.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY . .
RUN dotnet tool install dotnet-ef --version 10.0.16 --tool-path /tools && dotnet restore src/Ticketing.Api/Ticketing.Api.csproj && /tools/dotnet-ef migrations bundle -p src/Ticketing.Infrastructure -s src/Ticketing.Api --target-runtime linux-x64 -o /efbundle
FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /efbundle /app/efbundle
COPY --from=build /src/src/Ticketing.Api/appsettings.json /app/
ENTRYPOINT ["/app/efbundle"]
