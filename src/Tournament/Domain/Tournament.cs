namespace MathTournament.TournamentService.Domain;

internal enum TournamentStatus { Draft, Registration, Running, Completed }

internal sealed class Tournament
{
    public required string Id { get; init; }
    public required string Organizer { get; init; }
    public bool IsDemo { get; init; }
    public string Name { get; set; } = "";
    public string Regulation { get; set; } = "";
    public string Senior { get; set; } = "";
    public DateTimeOffset Starts { get; set; }
    public DateTimeOffset Ends { get; set; }
    public TournamentStatus Status { get; set; }
    public long Revision { get; set; } = 1;
    public List<JuryMember> Jury { get; } = [];
    public List<Game> Games { get; } = [];
    public List<Team> Teams { get; } = [];

    public void EnsureEditable() =>
        Rules.Ensure(Status is TournamentStatus.Draft or TournamentStatus.Registration, "tournament_already_started");

    public void Configure(Settings settings)
    {
        EnsureEditable();
        Rules.Validate(settings);
        Name = settings.Name!;
        Regulation = settings.Regulation!;
        Senior = settings.Senior!;
        Starts = settings.Starts;
        Ends = settings.Ends;
        Jury.RemoveAll(member => !settings.Jury!.Contains(member.Id));
        Jury.AddRange(settings.Jury!.Except(Jury.Select(member => member.Id))
            .Select(id => new JuryMember { TournamentId = Id, Id = id }));
    }

    public void ConfigureGame(string gameId, GameSettings settings)
    {
        EnsureEditable();
        Rules.Validate(settings, gameId);
        var game = Games.SingleOrDefault(item => item.Id == gameId);
        if (game is null)
        {
            Rules.Ensure(Games.Count < 32, "game_limit_reached");
            game = new Game
            {
                TournamentId = Id,
                Id = gameId,
                Position = Games.Count == 0 ? 0 : Games.Max(item => item.Position) + 1
            };
            Games.Add(game);
        }

        game.Configure(settings);
    }

    public void DeleteGame(string gameId)
    {
        EnsureEditable();
        Rules.Ensure(Games.RemoveAll(game => game.Id == gameId) == 1, "game_not_found", 404);
    }

    public void Publish()
    {
        Rules.Ensure(Status == TournamentStatus.Draft && Games.Count > 0 &&
            !string.IsNullOrWhiteSpace(Regulation), "not_ready_to_publish");
        Status = TournamentStatus.Registration;
    }

    public void Register(TeamRegistration registration, string captain)
    {
        Rules.Ensure(Status == TournamentStatus.Registration, "registration_closed");
        Rules.Ensure(registration.Captain == captain, "captain_required", 403);
        Rules.Validate(registration);
        Rules.Ensure(!Teams.Any(team => team.Id == registration.Id ||
            team.Members.Any(member => registration.Members!.Contains(member.Id))), "team_or_member_already_registered");
        UniqueName(registration.Name!, null);
        Rules.Ensure(Teams.Count < 128, "team_limit_reached");
        Teams.Add(new Team
        {
            TournamentId = Id,
            Id = registration.Id!,
            Name = registration.Name!,
            Captain = captain,
            Members = registration.Members!.Select(id =>
                new Registration { TournamentId = Id, TeamId = registration.Id!, Id = id }).ToList()
        });
    }

    private void UniqueName(string name, Team? editing) =>
        Rules.Ensure(!Teams.Any(t => t != editing && string.Equals(t.Name.Trim(), name.Trim(),
            StringComparison.OrdinalIgnoreCase)), "team_name_taken");

    internal void ReviseTeam(string teamId, TeamRegistration edit)
    {
        Rules.Ensure(Status == TournamentStatus.Registration, "registration_closed");
        Rules.Ensure(edit.Id == teamId, "team_id_mismatch", 400);
        Rules.Validate(edit);
        var team = Teams.SingleOrDefault(t => t.Id == teamId);
        Rules.Ensure(team is not null, "team_not_found", 404);
        UniqueName(edit.Name!, team);
        var roster = edit.Members!;
        Rules.Ensure(!Teams.Any(t => t != team && t.Members.Any(m => roster.Contains(m.Id))),
            "team_or_member_already_registered");
        team.Name = edit.Name!;
        team.Captain = edit.Captain!;
        team.Members.RemoveAll(m => !roster.Contains(m.Id));
        foreach (var member in roster.Except(team.Members.Select(m => m.Id)).ToArray())
            team.Members.Add(new Registration { TournamentId = Id, TeamId = teamId, Id = member });
    }

    public void Start()
    {
        Rules.Ensure(Status == TournamentStatus.Registration, "registration_must_be_open");
        Rules.Ensure(Teams.Count >= 2 && Games.Count > 0, "two_teams_and_games_required");
        Status = TournamentStatus.Running;
    }

    internal bool TryComplete()
    {
        if (Status != TournamentStatus.Running || Games.Count == 0 || Games.Any(game => game.Status != GameStatus.Completed))
            return false;

        Status = TournamentStatus.Completed;
        return true;
    }
}

internal sealed class JuryMember
{
    public required string TournamentId { get; init; }
    public required string Id { get; init; }
}

internal sealed class Game
{
    public required string TournamentId { get; init; }
    public required string Id { get; init; }
    public int Position { get; init; }
    public GameStatus Status { get; private set; }
    public DateTimeOffset? SolutionsDue { get; private set; }
    public DateTimeOffset? AppealsDue { get; private set; }
    public long? SolutionsDueUnixMs { get; private set; }
    public long? AppealsDueUnixMs { get; private set; }
    public bool SolutionsClosed { get; private set; }
    public bool AppealsClosed { get; private set; }
    public List<PreparationAttempt> Attempts { get; } = [];

    internal PreparationAttempt? CurrentAttempt() => Attempts.MaxBy(attempt => attempt.Number);

    internal void Start(DateTimeOffset now)
    {
        Status = GameStatus.Running;
        SolutionsDue = now.AddSeconds(SolutionSeconds);
        AppealsDue = now.AddSeconds(AppealSeconds);
        SolutionsDueUnixMs = SolutionsDue.Value.ToUnixTimeMilliseconds();
        AppealsDueUnixMs = AppealsDue.Value.ToUnixTimeMilliseconds();
    }

    internal bool CloseSolutions(long now)
    {
        if (SolutionsClosed || !(SolutionsDueUnixMs <= now))
            return false;

        SolutionsClosed = true;
        return true;
    }

    internal bool CloseAppeals(long now)
    {
        if (AppealsClosed || !(AppealsDueUnixMs <= now))
            return false;

        AppealsClosed = true;
        return true;
    }

    internal bool TryComplete()
    {
        if (Status != GameStatus.Running || !SolutionsClosed || !AppealsClosed)
            return false;

        Status = GameStatus.Completed;
        return true;
    }
    public string Type { get; private set; } = "";
    public int SolutionSeconds { get; private set; }
    public int AppealSeconds { get; private set; }
    public List<GameTask> Tasks { get; } = [];
    public List<FormModifier> Modifiers { get; } = [];

    public void Configure(GameSettings settings)
    {
        Type = settings.Type!;
        SolutionSeconds = settings.SolutionSeconds;
        AppealSeconds = settings.AppealSeconds;
        Tasks.RemoveAll(item => !settings.Tasks!.Any(task => task!.Id == item.Id));
        var position = 0;
        foreach (var task in settings.Tasks!)
        {
            var item = Tasks.SingleOrDefault(item => item.Id == task!.Id);
            if (item is null)
            {
                item = new GameTask { TournamentId = TournamentId, GameId = Id, Id = task!.Id! };
                Tasks.Add(item);
            }

            item.Set(task!, position++);
        }

        Modifiers.RemoveAll(item => !settings.Modifiers!.ContainsKey(item.Id));
        foreach (var (id, value) in settings.Modifiers!)
        {
            var item = Modifiers.SingleOrDefault(item => item.Id == id);
            if (item is null)
            {
                item = new FormModifier { TournamentId = TournamentId, GameId = Id, Id = id };
                Modifiers.Add(item);
            }

            item.Value = value;
        }
    }
}

internal sealed class GameTask
{
    public required string TournamentId { get; init; }
    public required string GameId { get; init; }
    public required string Id { get; init; }
    public int Position { get; private set; }
    public string Statement { get; private set; } = "";
    public string Reference { get; private set; } = "";
    public decimal Correct { get; private set; }
    public decimal Incorrect { get; private set; }

    public void Set(TaskSettings settings, int position)
    {
        Position = position;
        Statement = settings.Statement!;
        Reference = settings.Reference!;
        Correct = settings.Correct;
        Incorrect = settings.Incorrect;
    }
}

internal sealed class FormModifier
{
    public required string TournamentId { get; init; }
    public required string GameId { get; init; }
    public required string Id { get; init; }
    public decimal Value { get; set; }
}

internal sealed class Team
{
    public required string TournamentId { get; init; }
    public required string Id { get; init; }
    public required string Name { get; set; }
    public required string Captain { get; set; }
    public List<Registration> Members { get; init; } = [];
}

internal sealed class Registration
{
    public required string TournamentId { get; init; }
    public required string TeamId { get; init; }
    public required string Id { get; init; }
}