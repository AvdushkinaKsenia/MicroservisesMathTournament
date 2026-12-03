# Scores

Автономный ASP.NET Core Host на .NET 10. Собственная SQLite мигрирует при старте через EF Core. Для HTTP по умолчанию используется `127.0.0.1:5102`. Для межхостового обмена настройте HTTPS.

## Конфигурация

| Ключ | Назначение |
|---|---|
| `Scores__Database` | Путь к собственной SQLite |
| `Scores__ProducerTokens__tournament`, `__team`, `__checking`, `__results` | Отдельный Bearer-токен каждого производителя, согласованный с отправителем |
| `Scores__ServiceToken` | Bearer-токен Scores, согласованный с Tournament и Results |
| `Scores__OperatorToken` | Отдельный токен операций восстановления и диагностики |
| `Scores__TournamentEvents`, `Scores__ResultsEvents` | Полные URL HTTP-входов соседних ролей |

Все шесть токенов обязательны, уникальны и задаются вне репозитория. Организатор использует свой интерфейс в Tournament. Scores принимает события через `POST /internal/events`. `GET /health` показывает готовность, а `GET /openapi/v1.json` описывает доступные HTTP-маршруты.

```powershell
dotnet restore MathTournament.sln
dotnet build MathTournament.sln --no-restore
dotnet run --project src/Scores.Host --no-build
```

Для воспроизводимой проверки без соседних сервисов и без ручной настройки токенов выполните:

```powershell
python tests/Scores.Checks/check_start.py
```

Скрипт запускает отдельный процесс Scores и локального HTTP-получателя, создаёт временную SQLite и подставляет случайные токены только для этого запуска. `SCORES_DOTNET` позволяет указать абсолютный путь к .NET 10.

## Подготовка игры

Tournament отправляет `TournamentStartedForScores` v1, `ReserveScoreboard` v2, `ReleaseScoreboard`, `GameStartedForScores`, `SolutionsClosed` и `AppealsClosed` v1. Форматы приведены в [общих контрактах](contracts.md). Резерв создаётся в контексте турнира, игры и попытки. Освобождение оставляет запись даже при ранней доставке. Старт требует совпадающего резерва и создаёт одну матрицу команд и задач. Повтор старта сохраняет ячейки.

Scores атомарно фиксирует Inbox, состояние и ответы Saga. После коммита Outbox отправляет ответ в Tournament. Временные ошибки повторяются с задержкой, постоянные 4xx попадают в DLQ. Оператор может вернуть конкретное сообщение через `/internal/outbox/{id}/retry` с уникальным `commandId` и причиной. Повтор сохраняет конверт и ID. Доставка at least once допускает перестановки. Ожидающие события повторно обрабатываются при получении зависимостей и при запуске процесса.
