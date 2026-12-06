# syntax=docker/dockerfile:1
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG TARGETARCH
ARG BUILD_CONFIGURATION=Release
ARG SKIP_TESTS=false
# Set by the release workflow from the release tag (v1.2.3 -> 1.2.3).
ARG VERSION=0.0.0-dev
WORKDIR /src

COPY ["Bento.sln", "./"]
COPY ["Bento.Api/Bento.Api.csproj", "Bento.Api/"]
COPY ["Bento.Tests/Bento.Tests.csproj", "Bento.Tests/"]
RUN dotnet restore "Bento.Tests/Bento.Tests.csproj"

COPY . .
# The test suite runs as part of the image build (--build-arg SKIP_TESTS=true
# to skip it). It needs no S3: the tests use an in-memory store.
RUN if [ "$SKIP_TESTS" != "true" ]; then \
      dotnet test "Bento.Tests/Bento.Tests.csproj" \
        -c $BUILD_CONFIGURATION --no-restore; \
    fi
RUN dotnet publish "Bento.Api/Bento.Api.csproj" -a $TARGETARCH \
      -c $BUILD_CONFIGURATION -o /app/publish /p:UseAppHost=false \
      /p:Version=$VERSION

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
# S3 certificates are checked against the OS trust store. To bake an internal
# CA into the image, put it next to this Dockerfile and uncomment:
#   USER root
#   COPY internal-ca.crt /usr/local/share/ca-certificates/internal-ca.crt
#   RUN update-ca-certificates
# Or, without rebuilding, mount the CA into a directory and add it at runtime
# with SSL_CERT_DIR=/etc/ssl/certs:/certs/ca (see deploy/docker-compose.yml).
#
# Temporary files: only layers of old `docker save` archives (whose digest is
# known only after reading them) are spooled to /tmp, one at a time per
# upload. Give /tmp room for the largest such layer (a volume or tmpfs).
ENV ASPNETCORE_HTTP_PORTS=8080 \
    ASPNETCORE_FORWARDEDHEADERS_ENABLED=true
EXPOSE 8080 8443
USER $APP_UID
COPY --from=build /app/publish .
ENTRYPOINT ["dotnet", "Bento.Api.dll"]
