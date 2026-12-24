using System.Text.Json;
using MathTournament.Contracts;

namespace MathTournament.ResultsService.Application.Events;

internal static class ScoresReadySnapshot
{
    internal static bool Matches(JsonElement first, JsonElement second)
    {
        try
        {
            var left = first.Deserialize<ScoresReady>();
            var right = second.Deserialize<ScoresReady>();
            return left?.Rows is not null && right?.Rows is not null
                && left.AppliedVerdicts is not null && right.AppliedVerdicts is not null
                && left.Rows.All(row => row is not null)
                && right.Rows.All(row => row is not null)
                && left.Rows.OrderBy(row => row.TeamId, StringComparer.Ordinal)
                    .SequenceEqual(right.Rows.OrderBy(row => row.TeamId, StringComparer.Ordinal))
                && left.AppliedVerdicts.Order(StringComparer.Ordinal)
                    .SequenceEqual(right.AppliedVerdicts.Order(StringComparer.Ordinal), StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
