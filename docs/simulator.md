# Simulator

Отдельный ASP.NET Core процесс с собственной SQLite. В Demo он имитирует поставщика бланков и создаёт тестовые факты от ролей team и checking. Встроенный сценарий берёт одну задачу на команду, выдаёт первичный вердикт и закрывает оба манифеста по событиям Tournament.

| Параметр | Назначение |
|---|---|
| `Simulator__Enabled` | `true` для Demo. По умолчанию выключено |
| `Simulator__Database` | Путь к собственной SQLite |
| `Simulator__TournamentEvents`, `Simulator__ScoresEvents` | URL входящих событий каждого получателя с маршрутом `/internal/events` |
| `Simulator__TournamentToken` | Токен Tournament для событий и fixture |
| `Simulator__FormsToken` | Токен производителя `simulator` для ответов на резерв и освобождение |
| `Simulator__TeamToken`, `Simulator__CheckingToken` | Разные токены внешних ролей, из конфигурации Scores |
| `Simulator__JuryId` | ID члена жюри турниров, используемый в тестовых вердиктах |

Токены задаются вне репозитория. Для Tournament настраиваются поставщик `TournamentIntegration__Peers__forms__Producer=simulator`, `Endpoint` с адресом `/internal/events`, `FixtureEndpoint` с адресом `/internal/fixtures`, `OutgoingToken` с токеном Tournament и `ReplyToken` с токеном Simulator. В Tournament также включается `Demo__Enabled`.

Fixture вызывается организатором из API Tournament, который передаёт Simulator только свой интеграционный токен. Simulator требует совпадения владельца из `DemoTournamentOwnership` и текущей попытки из `GameStartedForSimulator`, а также открытого окна решений. Запрос сериализуется транзакцией SQLite по ключу турнира, игры и попытки. Резерв, освобождение, тестовые факты и манифесты сохраняются до отправки событий. Ответы поставщика бланков поступают от `simulator`, привязки и манифест от `team`, вердикты и манифест от `checking`. После перезапуска очередь продолжает отправлять сохранённые события с прежними ID.

```powershell
dotnet build MathTournament.sln
dotnet run --project src/Simulator --no-build
python tests/Scores.Checks/check_simulator.py
```

Процессная проверка автоматически запускает Scores, Simulator и HTTP-получатель ответов Saga. Отдельная проверка с реальным Tournament принимает путь к собранному `Tournament.dll` через `SCORES_TOURNAMENT_DLL`. Она проверяет последовательность команд, fixture, временную ошибку Results, восстановление доставки и итог 200:196 с HTTP-адаптером Results.

```powershell
python tests/Scores.Checks/check_tournament_peer.py
```
