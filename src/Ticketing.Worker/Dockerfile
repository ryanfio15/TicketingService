# Build and run the worker. Same shape as the API's image; see that file for why the copy is
# split and why the context is the repository root.
#
#   docker build -f src/Ticketing.Worker/Dockerfile -t ticketing-worker .

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY global.json Directory.Build.props Directory.Packages.props Ticketing.slnx ./
COPY src/Ticketing.Domain/Ticketing.Domain.csproj src/Ticketing.Domain/
COPY src/Ticketing.Application/Ticketing.Application.csproj src/Ticketing.Application/
COPY src/Ticketing.Infrastructure/Ticketing.Infrastructure.csproj src/Ticketing.Infrastructure/
COPY src/Ticketing.Api/Ticketing.Api.csproj src/Ticketing.Api/
COPY src/Ticketing.Worker/Ticketing.Worker.csproj src/Ticketing.Worker/
COPY tests/Ticketing.UnitTests/Ticketing.UnitTests.csproj tests/Ticketing.UnitTests/
COPY tests/Ticketing.IntegrationTests/Ticketing.IntegrationTests.csproj tests/Ticketing.IntegrationTests/

RUN dotnet restore src/Ticketing.Worker/Ticketing.Worker.csproj

COPY src/ src/

RUN dotnet publish src/Ticketing.Worker/Ticketing.Worker.csproj \
    --configuration Release \
    --no-restore \
    --output /app

# The runtime image, not the ASP.NET one: the worker serves nothing.
FROM mcr.microsoft.com/dotnet/runtime:10.0 AS final
WORKDIR /app

USER $APP_UID

COPY --from=build /app .

# No port. Every job polls outward, and spec section 13 gives each one a lease so several
# instances can run without doing the same work twice.

ENTRYPOINT ["dotnet", "Ticketing.Worker.dll"]
