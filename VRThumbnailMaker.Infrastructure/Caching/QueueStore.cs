using Microsoft.Data.Sqlite;

namespace VRThumbnailMaker.Infrastructure.Caching;

public sealed class QueueStore(string path)
{
    private SqliteConnection Open()
    {
        SQLitePCL.Batteries_V2.Init();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        try
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS QueueSnapshot (Id INTEGER PRIMARY KEY CHECK(Id = 1), Payload TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS QueueLog (Id INTEGER PRIMARY KEY AUTOINCREMENT, Stamp INTEGER NOT NULL, Payload TEXT NOT NULL);
                """;
            command.ExecuteNonQuery();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    public string? Load()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Payload FROM QueueSnapshot WHERE Id = 1";
        return command.ExecuteScalar() as string;
    }

    public void Save(string payload)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO QueueSnapshot VALUES (1, $payload) ON CONFLICT(Id) DO UPDATE SET Payload = excluded.Payload";
        command.Parameters.AddWithValue("$payload", payload);
        command.ExecuteNonQuery();
    }

    public IReadOnlyList<string> LoadLog()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Payload FROM QueueLog WHERE Stamp >= $cutoff ORDER BY Id DESC LIMIT 1000";
        command.Parameters.AddWithValue("$cutoff", DateTimeOffset.UtcNow.AddDays(-14).ToUnixTimeSeconds());
        using var reader = command.ExecuteReader();
        var result = new List<string>();
        while (reader.Read()) result.Add(reader.GetString(0));
        return result;
    }

    public void AppendLog(IReadOnlyList<string> entries)
    {
        if (entries.Count == 0) return;
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO QueueLog (Stamp,Payload) VALUES ($stamp,$payload)";
        var stamp = DateTimeOffset.UtcNow;
        command.Parameters.AddWithValue("$stamp", stamp.ToUnixTimeSeconds());
        var payload = command.Parameters.Add("$payload", SqliteType.Text);
        foreach (var entry in entries)
        {
            payload.Value = entry;
            command.ExecuteNonQuery();
        }
        command.CommandText = """
            DELETE FROM QueueLog WHERE Stamp < $cutoff OR Id NOT IN (SELECT Id FROM QueueLog ORDER BY Id DESC LIMIT 1000);
            """;
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$cutoff", stamp.AddDays(-14).ToUnixTimeSeconds());
        command.ExecuteNonQuery();
        transaction.Commit();
    }
}
