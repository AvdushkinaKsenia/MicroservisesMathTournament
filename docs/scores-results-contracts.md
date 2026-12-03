# Обмен между Scores и Results

Используйте [общий конверт и контракты Tournament](contracts.md).

## Факты Scores и снимок для Results

Для сообщений ниже в конверте обязателен `gameId`. Токены внешних ролей `team` и `checking` различаются, включая стенд Simulator.

| Тип | Версия | Отправитель → получатель | Данные |
|---|---:|---|---|
| `SolutionBound` | 1 | team → Scores | `anonymousId`, `teamId`, `taskId`, `formType` |
| `VerdictRecorded` | 1 | checking → Scores | `anonymousId`, `revision`, `outcome`, `juryId`, `authority` |
| `TeamSealed` | 1 | team → Scores | `anonymousIds`, полный список принятых решений |
| `ChecksSealed` | 1 | checking → Scores | `verdictEventIds`, полный список опубликованных вердиктов |
| `ScoresReady` | 2 | Scores → Results | `rows: [{ teamId, score }]`, `appliedVerdicts` |

В `VerdictRecorded` `revision: 1` соответствует `Correct` или `Incorrect`, `revision: 2` — `AppealUpheld` или `AppealRejected`. Допустимые значения `authority` — `Jury` и `Senior`. `ScoresReady` формируется только после закрытия обоих окон, сверки двух манифестов и обработки всех согласованных фактов. В нём одна строка на каждую команду, включая команды с нулём баллов. `appliedVerdicts` содержит подтверждённые ID из `ChecksSealed` в стабильном порядке. Семантический дубль не меняет счёт.

`GameFinalized` и `WinnerDetermined` Results отправляет в Tournament для переходов состояний. Scores может использовать те же схемы для показа официальных мест, а Simulator — как демо-потребитель. Состояние онлайн-таблицы и зачёта остаётся в базе каждого владельца.