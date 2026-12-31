# Build and run the worker. Same shape as the API's image; see that file for why the copy is
# split and why the context is the repository root.
#
#   docker build -f src/Ticketing.Worker/Dockerfile -t ticketing-worker .

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# .editorconfig carries the analyzer severities; see the API's Dockerfile.
COPY global.json Directory.Build.props Directory.Packages.props Ticketing.slnx .editorconfig ./
COPY src/Ticketing.Domain/Ticketing.Domain.csproj src/Ticketing.Domain/
COPY src/Ticketing.Contracts/Ticketing.Contracts.csproj src/Ticketing.Contracts/
COPY src/Ticketing.Application/Ticketing.Application.csproj src/Ticketing.Application/
COPY src/Ticketing.Infrastructure/Ticketing.Infrastructure.csproj src/Ticketing.Infrastructure/
COPY src/Ticketing.Api/Ticketing.Api.csproj src/Ticketing.Api/
COPY src/Ticketing.Worker/Ticketing.Worker.csproj src/Ticketing.Worker/

# No test projects; see the API's Dockerfile for why.
RUN dotnet restore src/Ticketing.Worker/Ticketing.Worker.csproj

COPY src/ src/

RUN dotnet publish src/Ticketing.Worker/Ticketing.Worker.csproj \
    --configuration Release \
    --no-restore \
    --output /app

# The ASP.NET image although the worker serves nothing. Serilog.AspNetCore depends on the ASP.NET
# Core shared framework, and without it the process exits before Main. CI starts this image to
# keep that from coming back.
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app

USER $APP_UID

COPY --from=build /app .

# No port. Every job polls outward, and takes a database lock for each pass (LockedJobService) so
# several instances can run without doing the same work twice.

ENTRYPOINT ["dotnet", "Ticketing.Worker.dll"]
