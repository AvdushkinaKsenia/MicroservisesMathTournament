using MathTournament.Contracts;

namespace MathTournament.ResultsService.Domain;

public sealed record TournamentTeamTotal(
    string TeamId,
    decimal TotalScore,
    int TotalPoints);

public sealed record TournamentRank(
    string TeamId,
    decimal TotalScore,
    int TotalPoints,
    int Place,
    bool IsWinner);

public static class RankingCalculator
{
    public static int PointsForPlace(int place) => 100 - 2 * (place - 1);

    // Расчёт мест и турнирных очков в отдельной игре.
    public static IReadOnlyList<Standing> CalculateGame(
        IEnumerable<TeamScore> source)
    {
        ArgumentNullException.ThrowIfNull(source);

        var rows = source.ToArray();

        if (rows.Length == 0)
        {
            throw new ArgumentException(
                "At least one score row is required.",
                nameof(source));
        }

        if (rows.Any(x => string.IsNullOrWhiteSpace(x.TeamId)))
        {
            throw new ArgumentException(
                "Every score row must contain a team ID.",
                nameof(source));
        }

        if (rows.Select(x => x.TeamId)
            .Distinct(StringComparer.Ordinal)
            .Count() != rows.Length)
        {
            throw new ArgumentException(
                "Duplicate team score.",
                nameof(source));
        }

        var sorted = rows
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.TeamId, StringComparer.Ordinal)
            .ToArray();

        var result = new List<Standing>(sorted.Length);

        decimal? previousScore = null;
        var currentPlace = 0;

        for (var index = 0; index < sorted.Length; index++)
        {
            var row = sorted[index];

            // При равных баллах команды получают одинаковое место.
            // Следующее место пропускается: 1, 2, 2, 4.
            if (previousScore is null || row.Score != previousScore)
            {
                currentPlace = index + 1;
            }

            var points = PointsForPlace(currentPlace);

            result.Add(new Standing(
                TeamId: row.TeamId,
                Score: row.Score,
                Place: currentPlace,
                Points: points));

            previousScore = row.Score;
        }

        return result;
    }

    // Расчёт накопительной таблицы турнира.
    public static IReadOnlyList<TournamentRank> CalculateTournament(
        IEnumerable<TournamentTeamTotal> source)
    {
        ArgumentNullException.ThrowIfNull(source);

        var rows = source.ToArray();

        if (rows.Any(x => string.IsNullOrWhiteSpace(x.TeamId)))
        {
            throw new ArgumentException(
                "Every tournament row must contain a team ID.",
                nameof(source));
        }

        if (rows.Select(x => x.TeamId)
            .Distinct(StringComparer.Ordinal)
            .Count() != rows.Length)
        {
            throw new ArgumentException(
                "Duplicate tournament team.",
                nameof(source));
        }

        var sorted = rows
            .OrderByDescending(x => x.TotalPoints)
            .ThenBy(x => x.TeamId, StringComparer.Ordinal)
            .ToArray();

        var result = new List<TournamentRank>(sorted.Length);

        var previousPoints = int.MinValue;
        var currentPlace = 0;

        for (var index = 0; index < sorted.Length; index++)
        {
            var row = sorted[index];

            if (row.TotalPoints != previousPoints)
            {
                currentPlace = index + 1;
            }

            result.Add(new TournamentRank(
                TeamId: row.TeamId,
                TotalScore: row.TotalScore,
                TotalPoints: row.TotalPoints,
                Place: currentPlace,
                IsWinner: currentPlace == 1));

            previousPoints = row.TotalPoints;
        }

        return result;
    }
}