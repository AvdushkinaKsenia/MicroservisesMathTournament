using System.Globalization;
using System.Text.Json;

namespace MathTournament.ResultsService.Application.Events;

internal static class EventDeadline
{
    // Older accepted UTC timestamps may use a space instead of T.
    internal static bool TryRead(JsonElement value, out DateTimeOffset deadline)
    {
        deadline = default;
        return value.ValueKind == JsonValueKind.String &&
            DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out deadline) && deadline.Offset == TimeSpan.Zero;
    }
}
