namespace Scores.Host;

internal static class PublicEndpoints
{
    internal static void Map(WebApplication app)
    {
        app.MapGet("/tournaments/{id}/scoreboard", BoardAsync)
            .WithSummary("Read the current public scoreboard")
            .Produces<PublicScoreboard>().Produces<ApiError>(404);
        app.MapGet("/tournaments/{id}/games/{gameId}/scores", GameAsync)
            .WithSummary("Read public scores and official places for one game")
            .Produces<GameScoresView>().Produces<ApiError>(404);
        app.MapGet("/tournaments/{id}/scoreboard/stream", StreamAsync)
            .WithSummary("Subscribe to committed public scoreboard snapshots")
            .Produces(200, contentType: "text/event-stream").Produces<ApiError>(404).Produces<ApiError>(429);
    }

    private static async Task<IResult> BoardAsync(string id, ScoreboardFeed feed, CancellationToken cancellationToken)
    {
        if (!EventProtocol.Key(id))
            return Missing();
        var snapshot = await feed.GetAsync(id, cancellationToken);
        return snapshot is null ? Missing() : Results.Text(snapshot.Json, "application/json");
    }

    private static async Task<IResult> GameAsync(string id, string gameId, ScoreboardFeed feed, CancellationToken cancellationToken)
    {
        if (!EventProtocol.Key(id) || !EventProtocol.Key(gameId))
            return Missing();
        var snapshot = await feed.GetAsync(id, cancellationToken);
        var game = snapshot?.Board.Games.SingleOrDefault(x => x.GameId == gameId);
        return game is null ? Missing() : Results.Ok(game);
    }

    private static async Task StreamAsync(string id, ScoreboardFeed feed, HttpContext context)
    {
        var canceled = context.RequestAborted;
        using var subscription = EventProtocol.Key(id) ? await feed.SubscribeAsync(id, canceled) : null;
        if (subscription is null)
        {
            await Missing().ExecuteAsync(context);
            return;
        }

        context.Response.ContentType = "text/event-stream";
        context.Response.Headers.CacheControl = "no-cache";
        context.Response.Headers["X-Accel-Buffering"] = "no";

        try
        {
            await WriteAsync(subscription.Initial, context, canceled);
            while (!canceled.IsCancellationRequested)
            {
                using var heartbeat = CancellationTokenSource.CreateLinkedTokenSource(canceled);
                heartbeat.CancelAfter(TimeSpan.FromSeconds(15));
                ScoreboardSnapshot? snapshot = null;
                try { snapshot = await subscription.Updates.Reader.ReadAsync(heartbeat.Token); }
                catch (OperationCanceledException) when (!canceled.IsCancellationRequested) { }

                if (snapshot is not null)
                    await WriteAsync(snapshot, context, canceled);
                else
                {
                    await context.Response.WriteAsync(": heartbeat\n\n", canceled);
                    await context.Response.Body.FlushAsync(canceled);
                }
            }
        }
        catch (OperationCanceledException) when (canceled.IsCancellationRequested) { }
    }

    private static async Task WriteAsync(ScoreboardSnapshot snapshot, HttpContext context, CancellationToken canceled)
    {
        await context.Response.WriteAsync($"id: {snapshot.Board.Version}\ndata: {snapshot.Json}\n\n", canceled);
        await context.Response.Body.FlushAsync(canceled);
    }

    private static IResult Missing() => Results.NotFound(new ApiError("scoreboard_not_found"));
}
