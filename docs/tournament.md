# Tournament

Tournament запускается отдельно и при старте применяет миграции к своей SQLite. Порт в примере предназначен для локального стенда. Для доступа по сети требуются TLS и защищённая передача учётных данных.

## Локальный запуск

Из корня решения в PowerShell:

```powershell
$env:ASPNETCORE_URLS = 'http://127.0.0.1:5101'
$env:ConnectionStrings__Tournament = 'Data Source=tournament.db;Default Timeout=5'
$env:TournamentAuth__Actors__organizer__Role = 'Organizer'
$env:TournamentAuth__Actors__organizer__Token = [guid]::NewGuid().ToString('N')
$env:TournamentAuth__Actors__captain-a__Role = 'Captain'
$env:TournamentAuth__Actors__captain-a__Token = [guid]::NewGuid().ToString('N')
$env:TournamentAuth__Actors__captain-b__Role = 'Captain'
$env:TournamentAuth__Actors__captain-b__Token = [guid]::NewGuid().ToString('N')
dotnet run --project src/Tournament
```

OpenAPI доступен на `/openapi/v1.json`. Для команд передавайте `Authorization: Bearer <token>`. Каждая команда требует `Idempotency-Key`. Для команды над существующим турниром добавьте `If-Match` с текущей ревизией из `GET /tournaments/{id}`. При повторе того же запроса используйте те же ключ и ревизию. Для следующей команды возьмите новую ревизию и новый ключ.

## Веб-интерфейс

Откройте [Математическую арену](http://127.0.0.1:5101/). Зритель видит опубликованные турниры. Для настройки турнира или регистрации команды нажмите кнопку учётной записи в боковой панели и введите токен Organizer или Captain из конфигурации сервера. Роль и идентификатор возвращает Tournament. Токен используется в памяти открытой страницы и сбрасывается при выходе или обновлении.

В интерфейсе Tournament доступны обзор, команды и игры. Онлайн-таблица и итоги появятся после подключения Scores и Results. Запуск отдельной игры появится вместе с Saga.

## Сценарий

1. Создать черновик через `POST /tournaments` с названием, датами, регламентом, жюри и старшим жюри.
2. Настроить игру через `PUT /tournaments/{id}/games/{gameId}` с задачами, множителями бланков и сроками.
3. Открыть регистрацию через `POST /tournaments/{id}/publish`. Владелец может обновлять регламент и жюри через `PATCH /tournaments/{id}` до старта.
4. Зарегистрировать минимум две команды через `POST /tournaments/{id}/teams` от имени их капитанов. В каждой команде четыре разных участника, включая капитана.
5. Вызвать `POST /tournaments/{id}/start`. В той же транзакции сохраняются статус, ответ команды и события для Scores и Results. При явном `Demo__Enabled=true` добавляется проекция для Simulator. Доставка Outbox и запуск отдельной игры через Saga — следующие этапы.

Публичное чтение доступно без токена и скрывает черновики, составы и закрытую часть заданий. Локальные квоты этого PR — 128 КиБ на HTTP-запрос, 200 запросов в минуту на группу маршрутов Tournament, до 32 игр и 128 команд на турнир. Список турниров поддерживает `limit` и `after`.

## Проверка

```sh
dotnet build MathTournament.sln
python tests/tournament_http.py
```

Проверка создаёт временную SQLite, проводит две команды через HTTP, проверяет откат при отказе записи в Outbox, затем останавливает и заново запускает процесс с той же базой.