using Microsoft.Data.Sqlite;

namespace MathTournament.TwoPhaseLab;

// Учебная модель двухфазной фиксации.
//
// Это прикладная имитация 2PC с тремя независимыми SQLite-базами,
// а не полноценная XA-транзакция.
// Участники не изменяют ресурс до получения решения координатора.

public sealed class Participant
{
    private readonly string _file;

    public string Name { get; }
    internal bool SameResource(Participant other) =>
        Name == other.Name || string.Equals(_file, other._file,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    public Participant(string name, string file)
    {
        Name = name;
        _file = Path.GetFullPath(file);

        var directory = Path.GetDirectoryName(
            Path.GetFullPath(file));

        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        using var connection = Open();
        using var command = connection.CreateCommand();

        command.CommandText = """
            CREATE TABLE IF NOT EXISTS resource
            (
                id INTEGER PRIMARY KEY,
                balance INTEGER NOT NULL
            );

            INSERT OR IGNORE INTO resource(id, balance)
            VALUES (1, 100);

            CREATE TABLE IF NOT EXISTS votes
            (
                id TEXT PRIMARY KEY,
                amount INTEGER NOT NULL,
                state TEXT NOT NULL
            );
            """;

        command.ExecuteNonQuery();
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(
            "Data Source=" + _file);

        connection.Open();

        return connection;
    }

    public long Balance
    {
        get
        {
            using var connection = Open();
            using var command = connection.CreateCommand();

            command.CommandText =
                "SELECT balance FROM resource WHERE id = 1";

            return (long)command.ExecuteScalar()!;
        }
    }

    internal bool HasVote(string transactionId, int amount)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT amount FROM votes WHERE id = $id";
        command.Parameters.AddWithValue("$id", transactionId);
        return command.ExecuteScalar() is long saved && saved == amount;
    }

    public string State(string transactionId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();

        command.CommandText = """
            SELECT state
            FROM votes
            WHERE id = $id
            """;

        command.Parameters.AddWithValue(
            "$id",
            transactionId);

        return (string?)command.ExecuteScalar() ?? "Unknown";
    }

    // Фаза 1: Prepare.
    //
    // Участник проверяет возможность операции и резервирует сумму.
    // Сам баланс пока не меняется.
    public bool Prepare(string transactionId, int amount)
    {
        if (amount <= 0)
        {
            throw new InvalidOperationException(
                "invalid_amount");
        }

        using var connection = Open();

        using var transaction =
            connection.BeginTransaction(deferred: false);

        using var command = connection.CreateCommand();

        command.Transaction = transaction;

        // Повторный Prepare с тем же ID идемпотентен.
        command.CommandText = """
            SELECT amount, state
            FROM votes
            WHERE id = $id
            """;

        command.Parameters.AddWithValue(
            "$id",
            transactionId);

        using (var reader = command.ExecuteReader())
        {
            if (reader.Read())
            {
                var savedAmount = reader.GetInt64(0);
                var savedState = reader.GetString(1);

                if (savedAmount != amount)
                {
                    throw new InvalidOperationException(
                        "transaction_payload_conflict");
                }

                return savedState is "Prepared" or "Committed";
            }
        }

        // Доступный остаток уменьшается на сумму всех
        // незавершённых резервирований.
        command.CommandText = """
            SELECT
                balance -
                COALESCE(
                    (
                        SELECT SUM(amount)
                        FROM votes
                        WHERE state = 'Prepared'
                    ),
                    0
                )
            FROM resource
            WHERE id = 1
            """;

        var available = (long)command.ExecuteScalar()!;

        var canCommit = available >= amount;

        command.CommandText = """
            INSERT INTO votes(id, amount, state)
            VALUES ($id, $amount, $state)
            """;

        command.Parameters.AddWithValue(
            "$amount",
            amount);

        command.Parameters.AddWithValue(
            "$state",
            canCommit ? "Prepared" : "Aborted");

        command.ExecuteNonQuery();

        transaction.Commit();

        return canCommit;
    }

    // Фаза 2: Commit или Abort.
    //
    // Участник выполняет только то решение,
    // которое записал координатор.
    public void Decide(
        string transactionId,
        string decision)
    {
        if (decision is not ("Commit" or "Abort"))
        {
            throw new InvalidOperationException(
                "invalid_decision");
        }

        using var connection = Open();

        using var transaction =
            connection.BeginTransaction(deferred: false);

        using var command = connection.CreateCommand();

        command.Transaction = transaction;

        command.CommandText = """
            SELECT amount, state
            FROM votes
            WHERE id = $id
            """;

        command.Parameters.AddWithValue(
            "$id",
            transactionId);

        long amount;
        string currentState;

        using (var reader = command.ExecuteReader())
        {
            if (!reader.Read())
            {
                throw new InvalidOperationException(
                    "transaction_not_prepared");
            }

            amount = reader.GetInt64(0);
            currentState = reader.GetString(1);
        }

        var targetState = decision == "Commit"
            ? "Committed"
            : "Aborted";

        // Повторное применение того же решения безопасно.
        if (currentState == targetState)
        {
            return;
        }

        if (currentState != "Prepared")
        {
            throw new InvalidOperationException(
                "decision_conflict");
        }

        // Только при Commit действительно списываем сумму.
        if (decision == "Commit")
        {
            command.CommandText = """
                UPDATE resource
                SET balance = balance - $amount
                WHERE id = 1
                """;

            command.Parameters.AddWithValue(
                "$amount",
                amount);

            command.ExecuteNonQuery();
        }

        command.CommandText = """
            UPDATE votes
            SET state = $state
            WHERE id = $id
            """;

        command.Parameters.AddWithValue(
            "$state",
            targetState);

        command.ExecuteNonQuery();

        transaction.Commit();
    }

    // Восстановление после сбоя.
    //
    // Если решение координатора ещё недоступно,
    // участник остаётся в Prepared и не угадывает решение.
    public bool Recover(
        string transactionId,
        DecisionChannel channel)
    {
        var decision = channel.Read(transactionId);

        if (decision is null)
        {
            return false;
        }

        Decide(transactionId, decision);

        return true;
    }
}

// Координатор хранит решение в собственной базе данных.
// После перезапуска он может восстановить уже принятое решение.
public sealed class Coordinator
{
    private readonly string _file;

    public Coordinator(string file)
    {
        _file = file;

        var directory = Path.GetDirectoryName(
            Path.GetFullPath(file));

        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        using var connection = Open();
        using var command = connection.CreateCommand();

        command.CommandText = """
            CREATE TABLE IF NOT EXISTS decisions
            (
                id TEXT PRIMARY KEY,
                decision TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS requests
            (
                id TEXT PRIMARY KEY,
                first_name TEXT NOT NULL,
                second_name TEXT NOT NULL,
                first_amount INTEGER NOT NULL,
                second_amount INTEGER NOT NULL
            );
            """;

        command.ExecuteNonQuery();
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(
            "Data Source=" + _file);

        connection.Open();

        return connection;
    }

    public string? Read(string transactionId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();

        command.CommandText = """
            SELECT decision
            FROM decisions
            WHERE id = $id
            """;

        command.Parameters.AddWithValue(
            "$id",
            transactionId);

        return (string?)command.ExecuteScalar();
    }

    // Записываем решение один раз.
    // Изменить уже сохранённое решение нельзя.
    public string Record(
        string transactionId,
        string decision)
    {
        if (decision is not ("Commit" or "Abort"))
        {
            throw new InvalidOperationException(
                "invalid_decision");
        }

        using var connection = Open();

        using var transaction =
            connection.BeginTransaction(deferred: false);

        using var command = connection.CreateCommand();

        command.Transaction = transaction;

        command.CommandText = """
            INSERT OR IGNORE INTO decisions(id, decision)
            VALUES ($id, $decision)
            """;

        command.Parameters.AddWithValue(
            "$id",
            transactionId);

        command.Parameters.AddWithValue(
            "$decision",
            decision);

        command.ExecuteNonQuery();

        command.CommandText = """
            SELECT decision
            FROM decisions
            WHERE id = $id
            """;

        var savedDecision =
            (string)command.ExecuteScalar()!;

        if (savedDecision != decision)
        {
            throw new InvalidOperationException(
                "decision_conflict");
        }

        transaction.Commit();

        return savedDecision;
    }

    private void BindRequest(string id, Participant first, Participant second, int a, int b)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$first", first.Name);
        command.Parameters.AddWithValue("$second", second.Name);
        command.Parameters.AddWithValue("$a", a);
        command.Parameters.AddWithValue("$b", b);
        command.CommandText = """
            INSERT OR IGNORE INTO requests(id, first_name, second_name, first_amount, second_amount)
            VALUES ($id, $first, $second, $a, $b)
            """;
        command.ExecuteNonQuery();
        command.CommandText = """
            SELECT 1 FROM requests WHERE id = $id AND first_name = $first
                AND second_name = $second AND first_amount = $a AND second_amount = $b
            """;
        if (command.ExecuteScalar() is null)
            throw new InvalidOperationException("transaction_payload_conflict");
        transaction.Commit();
    }

    // Полный цикл 2PC:
    // 1. Prepare обоих участников.
    // 2. Запись решения в БД координатора.
    // 3. Commit или Abort у участников.
    public string Run(
        string transactionId,
        Participant first,
        Participant second,
        int firstAmount,
        int secondAmount,
        bool stopAfterDecision = false)
    {
        if (first.SameResource(second))
            throw new InvalidOperationException("duplicate_participant");
        if (firstAmount <= 0 || secondAmount <= 0)
            throw new InvalidOperationException("invalid_amount");

        var savedDecision = Read(transactionId);
        // Старые решения не содержат параметров. Сверяем оба голоса до выдачи решения.
        if (savedDecision is not null &&
            (!first.HasVote(transactionId, firstAmount) || !second.HasVote(transactionId, secondAmount)))
            throw new InvalidOperationException("transaction_payload_conflict");

        BindRequest(transactionId, first, second, firstAmount, secondAmount);

        if (savedDecision is null)
        {
            var firstCanCommit =
                first.Prepare(transactionId, firstAmount);

            var secondCanCommit =
                second.Prepare(transactionId, secondAmount);

            var decision =
                firstCanCommit && secondCanCommit
                    ? "Commit"
                    : "Abort";

            savedDecision = Record(
                transactionId,
                decision);
        }

        // Имитируем падение координатора после записи решения,
        // но до его отправки участникам.
        if (!stopAfterDecision)
        {
            first.Decide(transactionId, savedDecision);
            second.Decide(transactionId, savedDecision);
        }

        return savedDecision;
    }
}

// Имитирует отдельный канал, через который участник
// узнаёт сохранённое решение координатора.
public sealed class DecisionChannel(Coordinator coordinator)
{
    public bool Available { get; set; } = true;

    public string? Read(string transactionId)
    {
        if (!Available)
        {
            throw new HttpRequestException(
                "Coordinator unavailable; participant remains Prepared.");
        }

        return coordinator.Read(transactionId);
    }
}

// Демонстрация трёх сценариев.
public static class Example
{
    public static string Run(string folder)
    {
        Directory.CreateDirectory(folder);

        var log = new List<string>
        {
            "Educational 2PC model.",
            "Three independent SQLite databases.",
            "Application-level reservations; not XA."
        };

        void Scenario(
            string name,
            int secondAmount,
            bool simulateCrash)
        {
            var root = Path.Combine(folder, name);

            var participantA = new Participant(
                "A",
                Path.Combine(root, "a.db"));

            var participantB = new Participant(
                "B",
                Path.Combine(root, "b.db"));

            var coordinator = new Coordinator(
                Path.Combine(root, "coordinator.db"));

            log.Add("");
            log.Add(name + ": Prepare A and B.");

            if (simulateCrash)
            {
                participantA.Prepare("tx", 10);
                participantB.Prepare("tx", 10);

                var unavailableChannel =
                    new DecisionChannel(coordinator)
                    {
                        Available = false
                    };

                try
                {
                    participantA.Recover(
                        "tx",
                        unavailableChannel);
                }
                catch (HttpRequestException)
                {
                    log.Add(
                        "Coordinator unavailable. A remains "
                        + participantA.State("tx")
                        + ", balance="
                        + participantA.Balance);
                }

                // Координатор перезапускается.
                coordinator = new Coordinator(
                    Path.Combine(root, "coordinator.db"));

                // Записывает устойчивое решение.
                coordinator.Record("tx", "Commit");

                var availableChannel =
                    new DecisionChannel(coordinator);

                participantA.Recover(
                    "tx",
                    availableChannel);

                participantB.Recover(
                    "tx",
                    availableChannel);
            }
            else
            {
                coordinator.Run(
                    "tx",
                    participantA,
                    participantB,
                    firstAmount: 10,
                    secondAmount: secondAmount);
            }

            log.Add(
                name
                + ": decision="
                + coordinator.Read("tx")
                + ", A="
                + participantA.State("tx")
                + ", B="
                + participantB.State("tx")
                + ", balances="
                + participantA.Balance
                + "/"
                + participantB.Balance);
        }

        Scenario(
            name: "commit",
            secondAmount: 10,
            simulateCrash: false);

        Scenario(
            name: "abort",
            secondAmount: 110,
            simulateCrash: false);

        Scenario(
            name: "recovery",
            secondAmount: 10,
            simulateCrash: true);

        return string.Join(Environment.NewLine, log);
    }
}