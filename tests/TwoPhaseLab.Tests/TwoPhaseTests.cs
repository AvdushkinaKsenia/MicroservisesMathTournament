using System.Net;
using MathTournament.TwoPhaseLab;
using Xunit;

namespace TwoPhaseLab.Tests;

public sealed class TwoPhaseTests
{
    private static (
        string Root,
        Participant A,
        Participant B,
        Coordinator Coordinator)
        CreateScenario()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "two-phase-" + Guid.NewGuid().ToString("N"));

        var participantA = new Participant(
            "A",
            Path.Combine(root, "a.db"));

        var participantB = new Participant(
            "B",
            Path.Combine(root, "b.db"));

        var coordinator = new Coordinator(
            Path.Combine(root, "coordinator.db"));

        return (
            root,
            participantA,
            participantB,
            coordinator);
    }

    [Theory]
    [InlineData(10, "Commit")]
    [InlineData(110, "Abort")]
    public void RestartRejectsChangedRequestBeforeDeliveringDecision(int amount, string decision)
    {
        var s = CreateScenario();
        Assert.Equal(decision, s.Coordinator.Run("tx", s.A, s.B, 10, amount, true));
        var restarted = new Coordinator(Path.Combine(s.Root, "coordinator.db"));
        Assert.Throws<InvalidOperationException>(() => restarted.Run("tx", s.A, s.B, 11, amount));
        Assert.Throws<InvalidOperationException>(() => restarted.Run("tx", s.A, s.B, 10, amount + 1));
        Assert.Throws<InvalidOperationException>(() => restarted.Run("tx", s.B, s.A, amount, 10));
        Assert.Equal("Prepared", s.A.State("tx"));
        Assert.Equal(100, s.A.Balance);
        Assert.Equal(decision, restarted.Run("tx", s.A, s.B, 10, amount));
        Assert.Throws<InvalidOperationException>(() => restarted.Run("tx", s.A, s.B, 11, amount));
        Assert.Equal(decision == "Commit" ? 90 : 100, s.A.Balance);
    }

    [Fact]
    public void DuplicateParticipantCannotReserveFundsOrBindRequest()
    {
        var s = CreateScenario();
        var alias = new Participant("Alias", Path.Combine(s.Root, ".", "a.db"));
        var sameName = new Participant("A", Path.Combine(s.Root, "other.db"));
        foreach (var second in new[] { s.A, alias, sameName })
        {
            foreach (var amount in new[] { 10, 11 })
                Assert.Equal("duplicate_participant", Assert.Throws<InvalidOperationException>(
                    () => s.Coordinator.Run("tx", s.A, second, 10, amount)).Message);
        }
        Assert.Equal("Unknown", s.A.State("tx"));
        Assert.Null(s.Coordinator.Read("tx"));
        Assert.Equal("Commit", s.Coordinator.Run("tx", s.A, s.B, 100, 100));
    }

    [Fact]
    public void CommitIsDurableAndIdempotentAfterCoordinatorRestart()
    {
        var scenario = CreateScenario();

        var decision = scenario.Coordinator.Run(
            "tx",
            scenario.A,
            scenario.B,
            firstAmount: 10,
            secondAmount: 10,
            stopAfterDecision: true);

        Assert.Equal("Commit", decision);

        // Координатор записал решение, но ещё не отправил его участникам.
        Assert.Equal("Prepared", scenario.A.State("tx"));
        Assert.Equal("Prepared", scenario.B.State("tx"));

        // Балансы пока не изменились.
        Assert.Equal(100, scenario.A.Balance);
        Assert.Equal(100, scenario.B.Balance);

        // Имитируем перезапуск координатора.
        var restartedCoordinator = new Coordinator(
            Path.Combine(scenario.Root, "coordinator.db"));

        restartedCoordinator.Run(
            "tx",
            scenario.A,
            scenario.B,
            firstAmount: 10,
            secondAmount: 10);

        // Повторный запуск не должен повторно списывать деньги.
        restartedCoordinator.Run(
            "tx",
            scenario.A,
            scenario.B,
            firstAmount: 10,
            secondAmount: 10);

        Assert.Equal("Committed", scenario.A.State("tx"));
        Assert.Equal("Committed", scenario.B.State("tx"));

        Assert.Equal(90, scenario.A.Balance);
        Assert.Equal(90, scenario.B.Balance);

        Assert.Equal(
            "Commit",
            restartedCoordinator.Read("tx"));
    }

    [Fact]
    public void NoVoteCausesAbortAndReleasesReservation()
    {
        var scenario = CreateScenario();

        var decision = scenario.Coordinator.Run(
            "tx",
            scenario.A,
            scenario.B,
            firstAmount: 10,
            secondAmount: 110);

        Assert.Equal("Abort", decision);

        Assert.Equal("Aborted", scenario.A.State("tx"));
        Assert.Equal("Aborted", scenario.B.State("tx"));

        // При Abort баланс не списывается.
        Assert.Equal(100, scenario.A.Balance);
        Assert.Equal(100, scenario.B.Balance);

        // Резервирование участника A освобождено.
        Assert.True(
            scenario.A.Prepare(
                "another-transaction",
                100));
    }

    [Fact]
    public void ParticipantWaitsWhenCoordinatorIsUnavailable()
    {
        var scenario = CreateScenario();

        Assert.True(
            scenario.A.Prepare("tx", 80));

        Assert.True(
            scenario.B.Prepare("tx", 10));

        var channel = new DecisionChannel(
            scenario.Coordinator)
        {
            Available = false
        };

        // При недоступности координатора участник не должен
        // самостоятельно выбирать Commit или Abort.
        Assert.Throws<HttpRequestException>(
            () => scenario.A.Recover("tx", channel));

        Assert.Equal("Prepared", scenario.A.State("tx"));
        Assert.Equal(100, scenario.A.Balance);

        // Зарезервированные 80 единиц недоступны для другой операции.
        Assert.False(
            scenario.A.Prepare(
                "another-transaction",
                30));

        // Канал снова доступен, но координатор ещё не записал решение.
        channel.Available = true;

        Assert.False(
            scenario.A.Recover("tx", channel));

        Assert.Equal("Prepared", scenario.A.State("tx"));

        // Координатор принимает и сохраняет Abort.
        scenario.Coordinator.Record("tx", "Abort");

        Assert.True(
            scenario.A.Recover("tx", channel));

        Assert.Equal("Aborted", scenario.A.State("tx"));
        Assert.Equal(100, scenario.A.Balance);

        // Уже сохранённое решение нельзя изменить.
        Assert.Throws<InvalidOperationException>(
            () => scenario.Coordinator.Record("tx", "Commit"));
    }

    [Fact]
    public void PrepareIsIdempotentForSameTransactionAndAmount()
    {
        var scenario = CreateScenario();

        Assert.True(
            scenario.A.Prepare("tx", 25));

        Assert.True(
            scenario.A.Prepare("tx", 25));

        Assert.Equal("Prepared", scenario.A.State("tx"));
        Assert.Equal(100, scenario.A.Balance);
    }

    [Fact]
    public void PrepareRejectsDifferentPayloadForExistingTransaction()
    {
        var scenario = CreateScenario();

        Assert.True(
            scenario.A.Prepare("tx", 25));

        Assert.Throws<InvalidOperationException>(
            () => scenario.A.Prepare("tx", 40));
    }
}