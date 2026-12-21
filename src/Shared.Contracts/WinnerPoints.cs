namespace MathTournament.Contracts;

/// <summary>WinnerDetermined v1 uses one points convention for the entire table.</summary>
public static class WinnerPoints
{
    private static int ForPlace(int place) => 100 - 2 * (place - 1);

    public static Standing[] Normalize(Standing[] rows) =>
        rows.All(row => row.Points == row.Score)
            ? rows.Select(row => row with { Points = ForPlace(row.Place) }).ToArray()
            : rows;

    public static bool TryNormalize(Standing[] rows, out Standing[] normalized)
    {
        normalized = Normalize(rows);
        return normalized.All(row => row.Points == ForPlace(row.Place));
    }
}
