using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace MathTournament.TournamentService.Infrastructure;

internal sealed class WriteTransaction(TournamentDb db)
{
    internal async Task<T> Run<T>(Func<Task<T>> write, CancellationToken cancellationToken)
    {
        await db.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            var connection = (SqliteConnection)db.Database.GetDbConnection();
            // Reserve the writer before reading revisions or receipts.
            await using var transaction = connection.BeginTransaction(deferred: false);
            await using var enlisted = await db.Database.UseTransactionAsync(transaction, cancellationToken);
            var result = await write();
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return result;
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }
}