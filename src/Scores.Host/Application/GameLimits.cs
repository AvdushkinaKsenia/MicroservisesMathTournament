namespace Scores.Host;

internal sealed record GameLimits(int Teams, int Tasks, int Cells)
{
    internal static readonly GameLimits Standard = new(200, 200, 4096);
    internal static readonly GameLimits Scale = new(500, 32, 12500);
    internal int Verdicts => Cells * 2;

    internal bool Fits(int teams, int tasks) =>
        teams >= 2 && teams <= Teams && tasks >= 1 && tasks <= Tasks && (long)teams * tasks <= Cells;
}
