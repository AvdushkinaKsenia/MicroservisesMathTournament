using MathTournament.Contracts;

namespace Scores.Host;

internal sealed class GameScoreState
{
    public Dictionary<string, ScoreboardReservation> Attempts { get; init; } = new(StringComparer.Ordinal);
    public GameStartedForScores? Started { get; set; }
    public Dictionary<string, Dictionary<string, ScoreCell>> Cells { get; init; } = new(StringComparer.Ordinal);
    public bool SolutionsClosed { get; set; }
    public bool AppealsClosed { get; set; }
    public Dictionary<string, SolutionBinding> Bindings { get; init; } = new(StringComparer.Ordinal);
    private readonly HashSet<(string Team, string Task)> occupied;

    public GameScoreState() : this(null) { }

    internal GameScoreState(IEqualityComparer<(string Team, string Task)>? comparer) =>
        occupied = new(comparer);

    internal bool TryBind(SolutionBinding binding)
    {
        if (!occupied.Add((binding.TeamId, binding.TaskId))) return false;
        Bindings.Add(binding.AnonymousId, binding);
        return true;
    }

    public Dictionary<string, Dictionary<int, AppliedVerdict>> Verdicts { get; init; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> VerdictAliases { get; init; } = new(StringComparer.Ordinal);
    public Manifest? TeamManifest { get; set; }
    public Manifest? ChecksManifest { get; set; }
    public bool Ready { get; set; }
    public Standing[]? Official { get; set; }
}

internal sealed record ScoreboardReservation(string Status, ReserveScoreboard? Request, string? Reason = null);
internal sealed record ScoreCell(string Status = "NotSubmitted", decimal Points = 0);
internal sealed record AppliedVerdict(string EventId, CheckingVerdict Value);
internal sealed record Manifest(string EventId, HashSet<string> Ids);
