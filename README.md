# MathTournament

«Математическая арена» — учебный проект по распределённым системам. Проект включает три запланированных сервиса: Tournament для управления турнирами и играми, Scores для обработки баллов и Results для формирования мест и итогового зачёта.

В этой ветке доступен автономный Scores с собственной SQLite. Его сценарии запускаются с отдельными HTTP-адаптерами Tournament, Results, team и checking. См. [запуск и проверку Scores](docs/scores.md).

Для тестового стенда доступен отдельный [Simulator](docs/simulator.md). [Предложение по общей интеграции и Docker](docs/shared-stand-proposal.md) фиксирует конфигурацию, замечания к стыковке с Results и проверку с временной недоступностью его HTTP-входа.

## Сборка

Нужен .NET SDK 10. Из корня репозитория выполните:

```sh
dotnet restore MathTournament.sln
dotnet build MathTournament.sln --no-restore
dotnet run --project tests/Contracts.Checks --no-build
```

[Сообщения о старте турнира](docs/contracts.md)
