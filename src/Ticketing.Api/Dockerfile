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
# .editorconfig is not optional here. Directory.Build.props sets TreatWarningsAsErrors, and the
# analyzer severities that make the build clean (CA1716 on Error, CA1000 on Result<T>) live in
# .editorconfig -- without it the publish fails on rules the repository has deliberately turned off.
COPY global.json Directory.Build.props Directory.Packages.props Ticketing.slnx .editorconfig ./
COPY src/Ticketing.Domain/Ticketing.Domain.csproj src/Ticketing.Domain/
COPY src/Ticketing.Contracts/Ticketing.Contracts.csproj src/Ticketing.Contracts/
COPY src/Ticketing.Application/Ticketing.Application.csproj src/Ticketing.Application/
COPY src/Ticketing.Infrastructure/Ticketing.Infrastructure.csproj src/Ticketing.Infrastructure/
COPY src/Ticketing.Api/Ticketing.Api.csproj src/Ticketing.Api/
COPY src/Ticketing.Worker/Ticketing.Worker.csproj src/Ticketing.Worker/

# No test projects. .dockerignore excludes tests/, and restoring one project pulls only its own
# project references, so copying them would both fail and buy nothing. Restoring the solution
# instead would drag the test projects' packages into the image build for no benefit.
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

# No HEALTHCHECK here on purpose. /health/ready fails while SQL is unreachable, so an orchestrator
# taking the instance out of rotation on it is right, but Docker restarting the container is not:
# a restart does not bring the database back. The orchestrator owns liveness and readiness; spec
# section 13 gives it both endpoints.

ENTRYPOINT ["dotnet", "Ticketing.Api.dll"]
