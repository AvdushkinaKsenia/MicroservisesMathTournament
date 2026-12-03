
# Results

Results — отдельный микросервис проекта «Математическая арена».

Сервис отвечает за официальные места команд в играх, очки за места,
накопительную турнирную таблицу и определение победителей.

## Граница ответственности

Results не запускает игры, не управляет расписанием, не принимает
привязки решений и вердикты и не рассчитывает баллы за отдельные задачи.

Tournament управляет регламентом, участниками и жизненным циклом игр.
Scores рассчитывает баллы за задачи и публикует подтверждённый снимок.
Results использует этот снимок для формирования официальных итогов.

## Локальный запуск

Из корня репозитория:

```powershell
dotnet restore MathTournament.sln
dotnet build MathTournament.sln
dotnet run --project src/Results
```

По умолчанию сервис запускается на:

http://127.0.0.1:5103

## Проверка доступности

```http
GET /health
```

Пример ответа:

```json
{
  "service": "results",
  "status": "ok"
}
```

## OpenAPI

Документация API доступна по адресу:

http://127.0.0.1:5103/openapi/v1.json

## Конфигурация

| Параметр | Назначение | Значение по умолчанию |
|---|---|---|
| `Results:MaxRequestBodySizeBytes` | Максимальный размер HTTP-запроса | 131072 |

Секреты и токены не хранятся в файлах конфигурации.

## Этапы реализации

1. Автономный ASP.NET Core Host.
2. SQLite, EF Core и миграции.
3. Приём событий, Inbox, pending и quarantine.
4. Финализация одной игры и GameFinalized.
5. Надёжная отправка через Outbox.
6. Накопительная турнирная таблица и WinnerDetermined.
7. Публичное API результатов.
8. Восстановление после перезапуска и процессные тесты.

## Persistence

Results uses SQLite and Entity Framework Core 10.

Database location:

`src/Results/App_Data/results.db`

The database schema is managed through EF Core migrations.

Create a migration:

```powershell
dotnet ef migrations add MigrationName --project src/Results/Results.csproj --startup-project src/Results/Results.csproj --output-dir Infrastructure/Persistence/Migrations
```

Apply migrations:

```powershell
dotnet ef database update --project src/Results/Results.csproj --startup-project src/Results/Results.csproj
```

The application also applies existing migrations during startup.

## Persistence tables

| Table | Purpose |
|---|---|
| `InboxMessages` | Durable storage for incoming events |
| `OutboxMessages` | Durable storage for outgoing events |
| `Tournaments` | Tournament projections |
| `Games` | Game projections and readiness state |
| `GameResults` | Final results for individual games |
| `TournamentStandings` | Cumulative tournament standings |

The SQLite database file is excluded from Git.
Migration source files are committed to the repository.


