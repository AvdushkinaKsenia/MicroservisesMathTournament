# Контракты турнира

[Факты и снимок Scores для Results](scores-results-contracts.md).

Tournament отправляет события через HTTP с доставкой at least once. Получатель проверяет пару «удостоверенный отправитель — тип сообщения» и дедуплицирует по идентификатору. Глобального порядка доставки нет. Метка времени служит для аудита.

## Конверт v1

| Поле | Тип и назначение |
|---|---|
| `id` | UUID без дефисов. Транспортный повтор сохраняет ID. |
| `version` | Целое число, для этих DTO — 1. |
| `type` | Одно из имён в таблице ниже. |
| `producer` | Для этих сообщений — `tournament`. |
| `tournamentId` | Строковый ID турнира. |
| `gameId` | Для этих сообщений — `null`. |
| `occurredAt` | Время в ISO 8601, UTC. |
| `correlationId` | Совпадает с `tournamentId`. |
| `causationId` | ID причины либо `null`. |
| `data` | Объект выбранного типа. |

## Проекции

| Тип | Получатель | Поля `data` |
|---|---|---|
| `TournamentStartedForScores` | Scores | `name`, `teams: [{id, name}]`, `gameIds`, `juryIds`, `seniorJuryId`. Идентификаторы жюри нужны для проверки полномочий автора вердикта. |
| `TournamentStartedForResults` | Results | `teams: [{id, name}]`, `gameIds` в порядке игр, `tiePolicy: "SharedCompetition"`. |
| `TournamentStartedForSimulator` | Simulator в Demo | `teamIds`, `gameIds`. Контекст авторизации fixture проверяется отдельно на сервере. |

Проекции одного запуска имеют разные ID и общую причину. Проекции не содержат составов команд, заданий и эталонов.

## Подготовка отдельной игры

Общий конверт сохраняет форму. В сообщениях подготовки `gameId` обязателен. Ресурсные участники отвечают на `POST /internal/events` с собственным Bearer-токеном, согласованным `producer` и исходным `attemptId`.

| Тип | Версия | Получатель | Поля `data` |
|---|---:|---|---|
| `ReserveScoreboard` | 2 | Scores | `attemptId`, `deadline`, `teamIds`, `taskIds` |
| `ReserveForms` | 2 | Поставщик бланков | `attemptId`, `deadline`, `teamIds`, `taskIds`, `formTypes` |
| `ReleaseScoreboard`, `ReleaseForms` | 1 | Ресурс из имени сообщения | `attemptId` |
| `ScoreboardReserved`, `ScoreboardPreparationRejected`, `ScoreboardReleased` | 1 | Tournament | `attemptId`, необязательный `reason` |
| `FormsReserved`, `FormsPreparationRejected`, `FormsReleased` | 1 | Tournament | `attemptId`, необязательный `reason` |
| `GameStartedForScores` | 1 | Scores | `attemptId`, `solutionsDue`, `appealsDue`, `tasks: [{ id, correct, incorrect }]`, `modifiers` |
| `GameStartedForResults` | 1 | Results | `solutionsDue`, `appealsDue` |
| `GameStartedForForms` | 1 | Поставщик бланков | `attemptId`, `solutionsDue`, `appealsDue` |
| `GameStartedForSimulator` | 1 | Simulator в Demo | `attemptId`, `solutionsDue`, `appealsDue`, `taskIds`, `formTypes` |

При повторной доставке сохраняйте ID и содержимое события. При освобождении сохраняйте отметку о завершённой попытке даже при отсутствии резерва. Это позволяет проигнорировать поздний повтор `Reserve` для того же `attemptId`. Подтверждение `Released` отправляйте после локальной фиксации освобождения. Проекции запуска отправляются после подтверждения обоих резервов.

## Закрытие окон и приём итогов

Эти сообщения используют общий конверт версии 1.

| Тип | Отправитель → получатели | Данные |
|---|---|---|
| `SolutionsClosed`, `AppealsClosed` | Tournament → Scores, Results и Simulator в Demo | `data` содержит строку ISO 8601 с исходным UTC-сроком. `gameId` обязателен. |
| `GameFinalized` | Results → Tournament | `gameId` обязателен. `data` содержит полный массив `[{ teamId, score, place, points }]` по зарегистрированным командам. |
| `WinnerDetermined` | Results → Tournament | `gameId: null`. Формат массива тот же, `score` — сумма очков за игровые места, `place` — итоговое место, `points` — очки за итоговое место по формуле 100 − 2 × (place − 1). Победители занимают `place: 1`. |
| `TournamentCompleted` | Tournament → Simulator в Demo | `gameId: null`. Полный массив из применённого `WinnerDetermined`. |

В `GameFinalized` поле `score` содержит баллы за решения, а `points` — очки за место в игре по той же шкале. Оба события получает также Scores. После двух побед итоговая строка содержит `score = 200, place = 1, points = 100`. При ничьей место и очки совпадают у всех участников ничьей.

Схема v1 сохранена. Старые `WinnerDetermined` могли дублировать накопленную сумму в `points`. Повторно передаётся исходный конверт. Для суммы используется `score`, для победителей — `place`. Исправленные строки задним числом не публикуются. Расхождение с уже принятым итогом по-прежнему считается конфликтом.

Tournament принимает итог запущенной игры и сохраняет его до закрытия обоих окон. После применения `GameFinalized` можно запустить следующую игру. `WinnerDetermined` может прийти заранее. Турнир завершается после применения итогов всех игр и получения победителей. Повтор с другим ID и теми же строками, включая другой порядок строк, не изменяет состояние. Противоречащий уже сохранённому итог отклоняется с HTTP 409.

## Тестовые команды Simulator

Для демо-турнира Tournament отправляет Simulator `DemoTournamentOwnership` v1 с `gameId: null` и `data: { organizerId }`. Simulator сохраняет проекцию в своей БД. Проверьте аутентифицированного отправителя `tournament` и допустимый тип, как для остальных входящих событий. Эта проекция может прийти до или после других сообщений запуска.

В Demo Tournament вызывает настроенный HTTP `FixtureEndpoint` Simulator с авторизацией своего интеграционного клиента и телом `{ tournamentId, gameId, attemptId, organizerId }`. Simulator проверяет собственный явный флаг Demo, интеграционный токен, соответствие `organizerId` сохранённой проекции, актуальный `attemptId` из `GameStartedForSimulator` и открытое окно сдачи. При отсутствующей проекции или закрытом окне Simulator отклоняет запрос без побочных эффектов. Успешная генерация идемпотентна по `(tournamentId, gameId, attemptId)`. Турнирный токен пользователя в этом запросе не передаётся.
