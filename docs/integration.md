# Интеграционный стенд

Ветка `feature/integration` содержит общую конфигурацию, подключение существующего
интерфейса и проверки стенда. Сервисные ветки объединяются локально или внутри CI.
Точные версии PR №2, №8 и №9 закреплены в `integration/assemble.py`.

## Сборка и запуск

Требуются Git, .NET SDK 10, Python 3, OpenSSL, Docker Engine и Docker Compose v2.
Создайте временную ветку от `feature/integration` и выполните команды из корня проекта.

```text
git switch -c local/integration-check feature/integration
python integration/assemble.py
python integration/init.py
python integration/build-images.py
docker compose --env-file integration/.stand/.env -f compose.yml -f compose.demo.yml --profile demo up -d --wait
```

`init.py` создаёт уникальные токены и отдельные сертификаты в игнорируемом
каталоге `integration/.stand`. Если OpenSSL отсутствует в PATH, укажите путь через
`OPENSSL`. Каталог следует держать доступным только владельцу. На Windows права
на каталог задаются правами доступа файловой системы. Значения из `.env` видны
администратору Docker. Сертификаты действуют 30 дней. Для клиента доверяйте
`ca.crt` только в рамках стенда.

Откройте `https://localhost:8443`. В интерфейс можно войти, введя
`ORGANIZER_TOKEN` или токен капитана из локального `.env`. В основном Compose
Demo выключен. Для Demo используются одновременно `compose.demo.yml` и профиль
`demo`. Без Demo для запуска игры нужен подключённый сервис Forms.

Когда сопровождающий Results предоставит образ, выполните:

```text
python integration/build-images.py --results-image ИМЯ_ОБРАЗА
docker compose --env-file integration/.stand/.env -f compose.yml -f compose.demo.yml --profile demo --profile results up -d --wait
python tests/Integration/scenario.py --frontend --full
```

Образ Results должен принимать настройки Kestrel, содержать пользователя `app`,
иметь право записи в `/data` и использовать совместимый Debian-слой для установки
curl в образ стенда. Настройки приложения: `Results__DatabasePath`, маршруты
`/health/ready` и `/internal/events`. Эти параметры сопровождающий может сверить
по Compose перед передачей образа.

Порты 5101–5104 доступны только на loopback хоста для тестов и оператора.
Каждый сервис хранит SQLite в собственном именованном томе. Обычная остановка
стенда через `docker compose ... down` сохраняет тома.

## Межсервисная связь

| Отправитель → получатель | Идентификатор | Маршрут |
| --- | --- | --- |
| Tournament → Scores, Results, Simulator | `tournament` | `/internal/events` |
| Tournament → Simulator, создание фикстуры | `tournament` | `/internal/fixtures` |
| Simulator → Tournament | `simulator` | `/internal/events` |
| Simulator → Scores | `team`, `checking` | `/internal/events` |
| Scores → Tournament, Results | `scores` | `/internal/events` |
| Results → Tournament, Scores | `results` | `/internal/events` |

Scores использует свой текущий `ServiceToken` для обоих получателей. Идентичность
производителя и токен проверяются принимающим сервисом. Организатор, капитаны и
операторы используют отдельные токены. Операторские маршруты доступны через
loopback-порты. Frontend направляет только публичные запросы чтения в Scores и
Results. Для SSE отключена буферизация прокси. Учётные данные передаются вручную
только в исходный интерфейс Tournament. В конфигурации HTTPS учитывается DNS-имя
получателя, оно внесено в SAN сертификата и проверяется HTTP-клиентом или nginx.

Общими остаются контракты событий, настройки запуска и проверки. Сервисы используют
свои Outbox, Inbox и операции обработки конфликтов. Общая библиотека доставки
имела бы смысл после согласования общей модели повторов, DLQ и атомарной записи
с владельцами сервисов.

## Проверки и демонстрация

`python tests/Integration/scenario.py --frontend` проверяет публикацию,
регистрацию, авторизацию, восстановление доставки, компенсацию Saga, повтор
фикстуры, баллы, кеш и живой SSE. `--full` дополнительно требует реальные итоги
от Results, вторую игру и победителя. Для проверки сохранности данных команда
перезапуска передаётся последней через `--restart-command`, например командой
`docker compose ... restart`. Workflow интеграции запускает полный сценарий при
ручном запуске с параметром `results_image`.

Для запуска реальных .NET-процессов без Docker соберите объединённое решение
через `dotnet build MathTournament.sln -c Release`, установите PyYAML и выполните
`python tests/Integration/process_stand.py`. Эта проверка использует временные
файлы SQLite и HTTP только на loopback. Она сохраняет штатные проверки токенов.

**CAP.** Оператор приостанавливает доставку в Scores через
`POST /internal/outbox/delivery/scores/pause`. Tournament принимает команду запуска
и сохраняет событие в Outbox. В Scores проекция пока отсутствует. Оператор вызывает
`resume`, Scores получает проекцию, а GET и SSE показывают сохранённый снимок.
Повтор фикстуры не меняет начисленные баллы. Полная проверка также сверяет
официальные очки и победителя.

**Перестановка.** Отдельная проверка `tests/Scores.Checks/check_simulator_replay.py`
использует реальный Simulator и Scores для доставки событий в изменённом порядке.
Она сохранена и вызывается в CI интеграции. Сценарий с официальными результатами
требует готовый Results.

## Зависимости от Results

В PR №9 на `a8246ce` уже доступны маршруты приёма, авторизация и Outbox.
В этой версии ещё отсутствуют Dockerfile и миграции EF Core. Кроме того,
`TournamentFinalizer` запрашивает строки для `WinnerDetermined` до сохранения
рассчитанной таблицы. Для полного сценария нужен образ с миграциями, корректными
официальными итогами и доставкой обоих событий в Tournament и Scores.

При запуске именно `a8246ce` на чистой SQLite запрос
`GET /api/tournaments/{id}/games/{gameId}/results` вернул HTTP 500. В логах Results
зафиксирована ошибка `SQLite Error 1: no such table: InboxMessages`. Доставка
`TournamentStartedForResults`, закрытий окон и `ScoresReady` не проходит.
`/health/ready` отвечает даже с пустой схемой, поэтому для готового образа нужен
также успешный запрос к таблицам. Зафиксирован результат штатного прогона без
подмены Results и без ручной подготовки его SQLite.
