using Microsoft.Data.Sqlite;

namespace MathTournament.Simulation;

internal sealed class SimulatorDb(SimulatorSettings settings)
{
    internal const int SchemaVersion = 3;

    internal void Migrate()
    {
        using var session = Open(write: true);
        var version = session.One("PRAGMA user_version", row => row.GetInt32(0));
        if (version == 0)
            session.Exec(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Infrastructure", "001_initial.sql")));
        if (version is 0 or 1)
            session.Exec(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Infrastructure", "002_demo_delivery.sql")));
        if (version is 0 or 1 or 2)
            session.Exec(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Infrastructure", "003_load_fixtures.sql")));
        else if (version != SchemaVersion)
            throw new InvalidOperationException("Unsupported Simulator database schema.");
        session.Commit();
    }

    internal SimSession Open(bool write = false) => new(settings.ConnectionString, write);
}

internal sealed class SimSession : IDisposable
{
    private readonly SqliteConnection connection;
    private readonly SqliteTransaction? transaction;

    internal SimSession(string cs, bool write)
    {
        connection = new SqliteConnection(cs);
        connection.Open();
        transaction = write ? connection.BeginTransaction(deferred: false) : null;
    }

    internal void Exec(string sql, params (string Key, object? Value)[] args)
    {
        using var command = Command(sql, args);
        command.ExecuteNonQuery();
    }

    internal T[] List<T>(string sql, Func<SqliteDataReader, T> convert, params (string Key, object? Value)[] args)
    {
        using var command = Command(sql, args);
        using var reader = command.ExecuteReader();
        var rows = new List<T>();
        while (reader.Read())
            rows.Add(convert(reader));
        return rows.ToArray();
    }

    internal T? One<T>(string sql, Func<SqliteDataReader, T> convert, params (string Key, object? Value)[] args) =>
        List(sql, convert, args).SingleOrDefault();

    private SqliteCommand Command(string sql, (string Key, object? Value)[] args)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (key, value) in args)
            command.Parameters.AddWithValue("$" + key, value ?? DBNull.Value);
        return command;
    }

    internal void Commit() => transaction!.Commit();

    public void Dispose()
    {
        transaction?.Dispose();
        connection.Dispose();
    }
}
