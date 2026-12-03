# Интеграционный стенд

Ветка `feature/integration` содержит общую конфигурацию, подключение существующего
интерфейса и проверки стенда. Сервисные ветки объединяются локально или внутри CI.
Точные версии PR №2, №8 и №9 закреплены в `integration/assemble.py`.

## Сборка и запуск

Требуются Git, .NET SDK 10, Python 3.12 или новее, OpenSSL, Docker Engine и Docker Compose v2. На Windows Docker Desktop должен использовать режим Linux-контейнеров. Проверьте версии команд из терминала: `git --version`, `dotnet --version`, `python --version`, `openssl version` и `docker compose version`.

Для свежего клона интеграционной ветки выполните:

```text
git clone --branch feature/integration https://github.com/AvdushkinaKsenia/MicroservisesMathTournament.git
cd MicroservisesMathTournament
git switch -c local/integration-check
```

Сборщик создаёт временные локальные merge-коммиты. Для этого Git должна быть известна ваша подпись коммитов. Если её ещё нет, задайте `git config user.name "<Имя>"` и `git config user.email "<email>"` в этом клоне. Ветку сборки используйте локально.

```text
python integration/assemble.py
```

Если все три проекта уже входят в рабочую копию, начните с инициализации стенда.

```text
python integration/init.py
python integration/build-images.py
docker compose --env-file integration/.stand/.env -f compose.yml -f compose.demo.yml --profile demo --profile results up -d --wait
```

`init.py` создаёт уникальные токены и отдельные сертификаты в игнорируемом
каталоге `integration/.stand`. Если OpenSSL отсутствует в PATH, укажите путь через
`OPENSSL`. Каталог следует держать доступным только владельцу. На Windows права
на каталог задаются правами доступа файловой системы. Значения из `.env` видны
администратору Docker. Сертификаты действуют 30 дней. Для клиента доверяйте
`ca.crt` только в рамках стенда. На Windows OpenSSL из Git for Windows можно указать через `$env:OPENSSL`. Если у OpenSSL задан путь к чужому конфигу, также укажите `$env:OPENSSL_CONF` на `mingw64/etc/ssl/openssl.cnf` из установки Git.

Откройте `https://localhost:8443`. В интерфейс можно войти, введя
`ORGANIZER_TOKEN` или токен капитана из локального `.env`. В основном Compose
Demo выключен. Для Demo используются одновременно `compose.demo.yml` и профиль
`demo`. Без Demo для запуска игры нужен подключённый сервис Forms.

В собранной ветке Results собирается из `src/Results/Dockerfile`. Compose задаёт
HTTPS на 8443 и проверяет `/health/ready`. При старте Results применяет EF Core
миграции к SQLite в своём томе.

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

### Сроки для внешних team и checking

В демонстрации Simulator получает оба срока в `GameStartedForSimulator`, затем события закрытия. Для внешней интеграции точка входа поставщика бланков — `GameStartedForForms` с `attemptId`, `solutionsDue` и `appealsDue` в UTC. Внешний адаптер передаёт сроки team и checking. В текущем стенде отдельные адресаты team и checking для событий закрытия не настраиваются.

Допуск решения и апелляции определяется по абсолютному UTC-сроку на стороне, принимающей запрос. Поздняя доставка события закрытия не продлевает окно. Уже принятые проверки и апелляции могут завершиться после закрытия. После закрытия решений team фиксирует `TeamSealed`, а checking публикует `ChecksSealed` после закрытия обоих окон и завершения всех принятых проверок и апелляций. События и факты связаны парой `tournamentId` и `gameId`; повтор сообщения сохраняет его `id`.

## Проверки и демонстрация

`python tests/Integration/scenario.py --frontend` проверяет публикацию,
регистрацию, авторизацию, восстановление доставки, компенсацию Saga, повтор
фикстуры, баллы, кеш и живой SSE. `--full` дополнительно требует реальные итоги
от Results, зачёт без победителя после первой игры, вторую игру и итогового победителя. Для проверки сохранности данных команда
перезапуска передаётся последней через `--restart-command`, например командой
`docker compose ... restart`. Workflow интеграции запускает полный сценарий при
каждом запуске со своим образом Results и проверяет итоговые таблицы в Chromium после перезапуска.

Для запуска реальных .NET-процессов без Docker соберите объединённое решение
через `dotnet build MathTournament.sln -c Release`, установите PyYAML и выполните
`python tests/Integration/process_stand.py --full`. Эта проверка использует временные
файлы SQLite и HTTP только на loopback. Она сохраняет штатные проверки токенов.

**CAP.** Оператор приостанавливает доставку в Scores через
`POST /internal/outbox/delivery/scores/pause`. Tournament принимает команду запуска
и сохраняет событие в Outbox. В Scores проекция пока отсутствует. Оператор вызывает
`resume`, Scores получает проекцию, а GET и SSE показывают сохранённый снимок.
Повтор фикстуры не меняет начисленные баллы. Полная проверка также сверяет
официальные очки и победителя.

**Перестановка.** Отдельная проверка `tests/Scores.Checks/check_simulator_replay.py`
использует реальный Simulator и Scores для доставки событий в изменённом порядке.
Она сохранена и вызывается в CI интеграции вместе с Results.Checks, Results.Tests
и TwoPhaseLab.Tests.

## Полная проверка

Запустите `python tests/Integration/scenario.py --frontend --full` на работающем
стенде. Сценарий проверяет готовность SQLite при запуске, завершение обеих
игр, доставку `GameFinalized` и `WinnerDetermined` в Tournament и Scores,
итоговые 200:196 и победителя в Results и на публичном маршруте frontend.
С `--browser` сценарий также проверяет зачёт до и после определения победителя, состояния задач и цвета обеих игр в Chromium.
Для Chromium нужен Playwright и доверие к CA стенда, способ настройки в Linux
показан в `.github/workflows/integration.yml`. Чтобы использовать установленный Chromium или Chrome, задайте `STAND_BROWSER_EXECUTABLE` абсолютным путём к его исполняемому файлу.

Для отдельной HTTP-проверки Results соберите Debug-версию и запустите `python tests/results_http.py`. Она поднимает локальный процесс с временной SQLite и проверяет раздельные турниры, предельное событие `ScoresReady` и признак победителя.

## Демонстрация преподавателю

1. Для запуска на пустых базах добавьте к команде Compose из инструкции
   `-p math-tournament-defense` перед `up`. Выберите новое имя проекта, если
   такой стенд уже запускался. Остановите предыдущий стенд перед запуском,
   чтобы освободить порты 5101–5104 и 8443.
2. Выполните `python tests/Integration/scenario.py --frontend --full`. Он
   создаст демонстрационный турнир, зарегистрирует две команды, покажет паузу
   доставки и компенсацию Saga, проведёт две игры и рассчитает итог 200:196.
   Для ручного просмотра выберите созданный турнир на `https://localhost:8443`.
3. Покажите отдельную модель 2PC командой `dotnet run --project src/TwoPhaseLab`.
   Программа выводит Prepare, Commit, Abort и поведение участников при
   недоступности и восстановлении координатора.
4. Для подтверждения перезапуска и повторной доставки откройте журнал
   `Check integration stand` в PR №10. В CI прогон использует отдельный проект
   Compose с новыми томами, запускает проверки всех участников и сверяет
   официальные итоги в Chromium после перезапуска.
