# Build and run the shard controller. Same shape as the API's image; see that file for why the copy is
# split and why the context is the repository root.
#
#   docker build -f src/Ticketing.Controller/Dockerfile -t ticketing-controller .

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# .editorconfig carries the analyzer severities; see the API's Dockerfile.
COPY global.json Directory.Build.props Directory.Packages.props Ticketing.slnx .editorconfig ./
COPY src/Ticketing.Domain/Ticketing.Domain.csproj src/Ticketing.Domain/
COPY src/Ticketing.Application/Ticketing.Application.csproj src/Ticketing.Application/
COPY src/Ticketing.Infrastructure/Ticketing.Infrastructure.csproj src/Ticketing.Infrastructure/
COPY src/Ticketing.Controller/Ticketing.Controller.csproj src/Ticketing.Controller/

# No test projects; see the API's Dockerfile for why.
RUN dotnet restore src/Ticketing.Controller/Ticketing.Controller.csproj

COPY src/ src/

RUN dotnet publish src/Ticketing.Controller/Ticketing.Controller.csproj \
    --configuration Release \
    --no-restore \
    --output /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app

USER $APP_UID

COPY --from=build /app .

# No port. Several can run: one works, and another takes over when it is gone.

ENTRYPOINT ["dotnet", "Ticketing.Controller.dll"]
