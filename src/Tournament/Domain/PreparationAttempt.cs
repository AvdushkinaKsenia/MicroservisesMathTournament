namespace MathTournament.TournamentService.Domain;

internal enum GameStatus { Configured, Running, Completed }
internal enum PreparationPhase { Scoreboard, Forms, Compensating, Succeeded, Compensated }
internal enum PreparationResource { Scoreboard, Forms }

internal sealed class PreparationAttempt
{
    public required string Id { get; init; }
    public required string TournamentId { get; init; }
    public required string GameId { get; init; }
    public required int Number { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? FinishedAt { get; set; }
    public required long DeadlineUnixMs { get; init; }
    public PreparationPhase Phase { get; private set; }
    public string? Failure { get; private set; }
    public bool ScoreboardReleased { get; private set; }
    public bool FormsReleased { get; private set; }

    internal DateTimeOffset Deadline() => DateTimeOffset.FromUnixTimeMilliseconds(DeadlineUnixMs);
    internal bool IsPreparing() => Phase is PreparationPhase.Scoreboard or PreparationPhase.Forms;
    internal bool HasExpired(DateTimeOffset now) => IsPreparing() && now.ToUnixTimeMilliseconds() >= DeadlineUnixMs;

    internal void WaitForForms() => Phase = PreparationPhase.Forms;
    internal void Succeed() => Phase = PreparationPhase.Succeeded;

    internal void BeginCompensation(string reason)
    {
        Phase = PreparationPhase.Compensating;
        Failure = reason;
    }

    internal bool ReceiveRelease(PreparationResource resource)
    {
        if (Phase != PreparationPhase.Compensating)
            return false;

        if (resource == PreparationResource.Scoreboard)
        {
            if (ScoreboardReleased) return false;
            ScoreboardReleased = true;
        }
        else
        {
            if (FormsReleased) return false;
            FormsReleased = true;
        }

        if (ScoreboardReleased && FormsReleased)
            Phase = PreparationPhase.Compensated;
        return true;
    }

    internal string Status() => IsPreparing() ? "Preparing" : Phase.ToString();
}