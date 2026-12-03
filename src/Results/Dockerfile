# Этап сборки.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build

WORKDIR /src

# Копируем решение целиком, поскольку Results использует Shared.Contracts.
COPY . .

RUN dotnet restore src/Results/Results.csproj

RUN dotnet publish src/Results/Results.csproj \
    --configuration Release \
    --output /app/publish \
    --no-restore

# Этап запуска.
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime

WORKDIR /app

# curl используется для проверки готовности контейнера.
RUN apt-get update \
    && apt-get install -y --no-install-recommends curl \
    && rm -rf /var/lib/apt/lists/* \
    && mkdir -p /data \
    && chown -R app:app /data

COPY --from=build /app/publish .

# Контейнер слушает порт 8080.
ENV ASPNETCORE_URLS=http://+:8080

# SQLite хранится вне каталога приложения.
ENV Results__DatabasePath=/data/results.db

EXPOSE 8080

# Не запускаем приложение от root.
USER app

HEALTHCHECK \
    --interval=30s \
    --timeout=5s \
    --start-period=20s \
    --retries=3 \
    CMD curl --fail --silent http://127.0.0.1:8080/health/ready || exit 1

ENTRYPOINT ["dotnet", "Results.dll"]