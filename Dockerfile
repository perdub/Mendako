# syntax=docker/dockerfile:1

# Stage 1: Build React + Tailwind frontend
FROM node:24-alpine AS frontend-build
WORKDIR /frontend

COPY frontend/package*.json ./
RUN --mount=type=cache,target=/root/.npm \
    npm ci

COPY frontend/ ./
RUN npm run build

# Stage 2: Build & publish .NET 11 backend
FROM mcr.microsoft.com/dotnet/sdk:11.0 AS backend-build
WORKDIR /build

COPY Mendako.slnx ./
COPY src/Mendako.csproj ./src/
RUN --mount=type=cache,target=/root/.nuget/packages \
    dotnet restore ./src/Mendako.csproj

COPY src/ ./src/
RUN --mount=type=cache,target=/root/.nuget/packages \
    dotnet publish ./src/Mendako.csproj -c Release -o /app/publish --no-restore

# Stage 3: Final ASP.NET runtime with libmsquic
FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS final
WORKDIR /app

RUN apt-get update && apt-get install -y --no-install-recommends \
        wget \
        ca-certificates \
    && . /etc/os-release \
    && wget -q "https://packages.microsoft.com/config/${ID}/${VERSION_ID}/packages-microsoft-prod.deb" -O /tmp/packages-microsoft-prod.deb \
    && dpkg -i /tmp/packages-microsoft-prod.deb \
    && rm -f /tmp/packages-microsoft-prod.deb \
    && apt-get update \
    && apt-get install -y --no-install-recommends libmsquic \
    && apt-get clean \
    && rm -rf /var/lib/apt/lists/*

COPY --from=backend-build /app/publish ./
COPY --from=frontend-build /frontend/dist ./wwwroot

EXPOSE 53/udp
EXPOSE 53/tcp
EXPOSE 8080/tcp
EXPOSE 8443/tcp
EXPOSE 8443/udp

ENV ASPNETCORE_URLS=http://+:8080

ENTRYPOINT ["dotnet", "Mendako.dll"]
