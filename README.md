# MathTournament

«Математическая арена» — учебный проект по распределённым системам. Проект включает три сервиса: Tournament для управления турнирами и играми, Scores для обработки баллов и Results для формирования мест и итогового зачёта.

Сейчас доступен самостоятельный Tournament с веб-интерфейсом. Scores и Results появятся в следующих PR.

## Сборка

Нужен .NET SDK 10. Из корня репозитория выполните:

```sh
dotnet restore MathTournament.sln
dotnet build MathTournament.sln --no-restore
dotnet run --project tests/Contracts.Checks --no-build
```

[Сообщения о старте турнира](docs/contracts.md)

[Запуск и проверка Tournament](docs/tournament.md)
