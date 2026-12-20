# syntax=docker/dockerfile:1

# Generate self-signed HTTPS dev certificate for Kestrel inside container
FROM mcr.microsoft.com/dotnet/sdk:11.0 AS cert-gen
RUN mkdir -p /https && dotnet dev-certs https -ep /https/aspnetapp.pfx -p mendako

# Base runtime stage (also used by Visual Studio Fast Mode debugging)
FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS base
WORKDIR /app

RUN groupadd --system --gid 10001 mendako \
    && useradd --system --uid 10001 --gid mendako --home-dir /home/mendako --create-home --shell /usr/sbin/nologin mendako \
    && mkdir -p /data /home/mendako/.aspnet/DataProtection-Keys \
    && chown -R mendako:mendako /app /data /home/mendako

RUN apt-get update && apt-get install -y --no-install-recommends \
        wget \
        ca-certificates \
        libcap2-bin \
    && . /etc/os-release \
    && wget -q "https://packages.microsoft.com/config/${ID}/${VERSION_ID}/packages-microsoft-prod.deb" -O /tmp/packages-microsoft-prod.deb \
    && dpkg -i /tmp/packages-microsoft-prod.deb \
    && rm -f /tmp/packages-microsoft-prod.deb \
    && apt-get update \
    && apt-get install -y --no-install-recommends libmsquic gosu iproute2 ndppd \
    && NR_ARCH="$(dpkg --print-architecture)" \
    && wget -q "https://download.newrelic.com/dot_net_agent/latest_release/newrelic-dotnet-agent_${NR_ARCH}.tar.gz" -O /tmp/newrelic-dotnet-agent.tar.gz \
    && tar -xzf /tmp/newrelic-dotnet-agent.tar.gz -C /usr/local \
    && rm -f /tmp/newrelic-dotnet-agent.tar.gz \
    && test -f /usr/local/newrelic-dotnet-agent/libNewRelicProfiler.so \
    && setcap 'cap_net_bind_service=+ep' "$(readlink -f "$(command -v dotnet)")" \
    && if [ -f /etc/ca-certificates.conf ]; then \
         sed -i 's|^mozilla/ISRG_Root_X2\.crt$|!mozilla/ISRG_Root_X2.crt|' /etc/ca-certificates.conf; \
         update-ca-certificates; \
       fi \
    && apt-get clean \
    && rm -rf /var/lib/apt/lists/*

COPY --from=cert-gen --chown=mendako:mendako /https/aspnetapp.pfx /https/aspnetapp.pfx
RUN chown mendako:mendako /https

ENV Ingress__KestrelHttpPort=5080
ENV Ingress__KestrelHttpsPort=5443
ENV Ingress__KestrelUdsPath=/tmp/mendako-kestrel.sock
ENV ASPNETCORE_Kestrel__Certificates__Default__Path=/https/aspnetapp.pfx
ENV ASPNETCORE_Kestrel__Certificates__Default__Password=mendako
ENV CORECLR_ENABLE_PROFILING=1
ENV CORECLR_PROFILER={36032161-FFC0-4B61-B559-F6C5D41BAE5A}
ENV CORECLR_NEWRELIC_HOME=/usr/local/newrelic-dotnet-agent
ENV CORECLR_PROFILER_PATH=/usr/local/newrelic-dotnet-agent/libNewRelicProfiler.so
ENV NEW_RELIC_LICENSE_KEY=eu01x0cef00c52cff07b0cb9adef0970c061NRAL
ENV NEW_RELIC_APP_NAME=mendako
ENV NEWRELIC_LOG_DIRECTORY=/tmp/newrelic-logs

EXPOSE 53/udp
EXPOSE 53/tcp
EXPOSE 80/tcp
EXPOSE 443/tcp
EXPOSE 443/udp
EXPOSE 853/tcp
EXPOSE 853/udp

# Stage 1: Build React + Tailwind frontend
FROM node:24-alpine AS frontend-build
WORKDIR /frontend

COPY frontend/package.json ./
RUN --mount=type=cache,target=/root/.npm \
    npm install

COPY frontend/ ./
RUN npm run build

# Stage 1b: Build Rust ingress native shared library (mendako_ingress)
FROM rust:1.88-bookworm AS rust-build
WORKDIR /ingress

COPY ingress/Cargo.toml ingress/Cargo.lock ingress/build.rs ./
COPY ingress/.cargo ./.cargo
COPY ingress/src ./src
RUN --mount=type=cache,target=/usr/local/cargo/registry \
    --mount=type=cache,target=/ingress/target \
    cargo build --release --jobs "$(nproc)" \
    && cp /ingress/target/release/libmendako_ingress.so /libmendako_ingress.so

# Stage 2: Build & publish .NET 11 backend
FROM mcr.microsoft.com/dotnet/sdk:11.0 AS backend-build
ARG BUILD_CONFIGURATION=Release
WORKDIR /build

COPY Mendako.slnx Directory.Build.props ./
COPY src/Mendako.csproj ./src/
COPY src/Mendako.Abstractions/Mendako.Abstractions.csproj ./src/Mendako.Abstractions/
COPY src/Mendako.Data/Mendako.Data.csproj ./src/Mendako.Data/
COPY src/Mendako.Runtime/Mendako.Runtime.csproj ./src/Mendako.Runtime/
COPY src/Mendako.Scripting/Mendako.Scripting.csproj ./src/Mendako.Scripting/
COPY src/Mendako.Dns/Mendako.Dns.csproj ./src/Mendako.Dns/
COPY src/Mendako.Core/Mendako.Core.csproj ./src/Mendako.Core/
COPY src/Mendako.Server/Mendako.Server.csproj ./src/Mendako.Server/
RUN --mount=type=cache,target=/root/.nuget/packages \
    dotnet restore ./src/Mendako.csproj

COPY src/ ./src/
RUN --mount=type=cache,target=/root/.nuget/packages \
    dotnet publish ./src/Mendako.csproj -c ${BUILD_CONFIGURATION} -m -o /app/publish

# Stage 3: Final image
FROM base AS final
ARG APP_VERSION=0.1.0-dev
ARG GIT_COMMIT=
ENV APP_VERSION=${APP_VERSION}
ENV GIT_COMMIT=${GIT_COMMIT}
ENV HOME=/home/mendako
WORKDIR /app

COPY --from=backend-build --chown=mendako:mendako /app/publish ./
COPY --from=frontend-build --chown=mendako:mendako /frontend/dist ./wwwroot
COPY --from=rust-build --chown=mendako:mendako /libmendako_ingress.so ./libmendako_ingress.so
COPY docker-entrypoint.sh /usr/local/bin/docker-entrypoint.sh
RUN sed -i 's/\r$//' /usr/local/bin/docker-entrypoint.sh \
    && chmod +x /usr/local/bin/docker-entrypoint.sh

VOLUME ["/data"]

ENTRYPOINT ["/usr/local/bin/docker-entrypoint.sh"]
