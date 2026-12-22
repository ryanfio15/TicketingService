# Build and run the API. Multi-stage so the shipped image carries no SDK and no source.
#
# Built from the repository root, not from this directory:
#   docker build -f src/Ticketing.Api/Dockerfile -t ticketing-api .
# Central package management means the build needs Directory.Packages.props and every csproj, so
# the context has to be the root.

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# The project files and the central version files first, so a source-only change reuses the
# restore layer. This is the whole reason the copy is split in two.
COPY global.json Directory.Build.props Directory.Packages.props Ticketing.slnx ./
COPY src/Ticketing.Domain/Ticketing.Domain.csproj src/Ticketing.Domain/
COPY src/Ticketing.Application/Ticketing.Application.csproj src/Ticketing.Application/
COPY src/Ticketing.Infrastructure/Ticketing.Infrastructure.csproj src/Ticketing.Infrastructure/
COPY src/Ticketing.Api/Ticketing.Api.csproj src/Ticketing.Api/
COPY src/Ticketing.Worker/Ticketing.Worker.csproj src/Ticketing.Worker/
COPY tests/Ticketing.UnitTests/Ticketing.UnitTests.csproj tests/Ticketing.UnitTests/
COPY tests/Ticketing.IntegrationTests/Ticketing.IntegrationTests.csproj tests/Ticketing.IntegrationTests/

RUN dotnet restore src/Ticketing.Api/Ticketing.Api.csproj

COPY src/ src/

RUN dotnet publish src/Ticketing.Api/Ticketing.Api.csproj \
    --configuration Release \
    --no-restore \
    --output /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app

# Non-root. The image needs to write nothing but its own logs, which go to stdout.
USER $APP_UID

COPY --from=build /app .

# Plain HTTP inside the container. TLS terminates at the ingress, which is what spec section 5
# assumes when it puts volumetric defence at the reverse proxy; HSTS and the redirect are still
# configured in the app for the hop that does reach it directly.
EXPOSE 8080
ENV ASPNETCORE_HTTP_PORTS=8080

# No HEALTHCHECK here on purpose. /health/ready checks SQL, Redis and RabbitMQ, so an
# orchestrator probing it is right but Docker restarting the container for a Redis blip is not --
# the app degrades on purpose rather than failing. The orchestrator owns liveness and readiness;
# spec section 13 gives it both endpoints.

ENTRYPOINT ["dotnet", "Ticketing.Api.dll"]
