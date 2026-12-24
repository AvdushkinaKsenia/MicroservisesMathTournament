using MathTournament.TournamentService.Application;

namespace MathTournament.TournamentService.Infrastructure;

internal sealed class GameWindowWorker(IServiceScopeFactory scopes, ILogger<GameWindowWorker> log)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(400));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<TournamentProgress>().CloseDueWindows(stoppingToken);
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                log.LogError(error, "Could not close the game windows.");
            }
        }
    }
}