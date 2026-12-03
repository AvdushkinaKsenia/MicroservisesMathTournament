# Контракты запуска турнира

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

Проекции одного запуска имеют разные ID и общую причину. Проекции не содержат составов команд, заданий и эталонов. Для следующих PR отдельно согласуются DTO закрытия окон и финализации.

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
