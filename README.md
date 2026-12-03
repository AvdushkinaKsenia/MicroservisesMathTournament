# MathTournament

«Математическая арена» — учебный проект по распределённым системам. Проект включает три запланированных сервиса: Tournament для управления турнирами и играми, Scores для обработки баллов и Results для формирования мест и итогового зачёта.

В текущей версии есть общие контракты и автоматическая проверка сборки. Сервисы появятся в следующих PR.

## Сборка

Нужен .NET SDK 10. Из корня репозитория выполните:

```sh
dotnet restore MathTournament.sln
dotnet build MathTournament.sln --no-restore
dotnet run --project tests/Contracts.Checks --no-build
```

[Сообщения о старте турнира](docs/contracts.md)