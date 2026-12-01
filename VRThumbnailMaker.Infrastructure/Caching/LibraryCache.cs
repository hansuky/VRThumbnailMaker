using Microsoft.Data.Sqlite;

namespace VRThumbnailMaker.Infrastructure.Caching;

public sealed class LibraryCache(string directory, int limitMegabytes)
{
    private static readonly object Initialization = new();
    private static bool initialized;

    private SqliteConnection Open()
    {
        lock (Initialization)
        {
            if (!initialized)
            {
                SQLitePCL.Batteries_V2.Init();
                initialized = true;
            }
        }
        Directory.CreateDirectory(directory);
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory, "library.sqlite"),
            Pooling = false
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS Media (
                Path TEXT PRIMARY KEY COLLATE NOCASE, Size INTEGER NOT NULL, Modified INTEGER NOT NULL,
                Details TEXT NOT NULL, Preview BLOB, Updated INTEGER NOT NULL
            );
            """;
        command.ExecuteNonQuery();
        return connection;
    }

    public (string Details, byte[]? Preview)? Read(string path, long size, long modified)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Details, Preview FROM Media WHERE Path=$path AND Size=$size AND Modified=$modified";
        command.Parameters.AddWithValue("$path", path);
        command.Parameters.AddWithValue("$size", size);
        command.Parameters.AddWithValue("$modified", modified);
        using var row = command.ExecuteReader();
        return row.Read() ? (row.GetString(0), row.IsDBNull(1) ? null : row.GetFieldValue<byte[]>(1)) : null;
    }

    public long SizeBytes()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT coalesce(sum(length(Path)+length(Details)+coalesce(length(Preview),0)+128),0) FROM Media";
        return (long)command.ExecuteScalar()!;
    }

    public void Clear()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM Media; VACUUM;";
        command.ExecuteNonQuery();
    }

    public void Write(string path, long size, long modified, string details, byte[]? preview)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT OR REPLACE INTO Media VALUES($path,$size,$modified,$details,$preview,$updated);
            DELETE FROM Media WHERE Path IN (
                SELECT Path FROM (
                    SELECT Path, sum(length(Path)+length(Details)+coalesce(length(Preview),0)+128)
                        OVER (ORDER BY Updated DESC, Path) AS Total FROM Media
                ) WHERE Total > $limit
            );
            """;
        command.Parameters.AddWithValue("$path", path);
        command.Parameters.AddWithValue("$size", size);
        command.Parameters.AddWithValue("$modified", modified);
        command.Parameters.AddWithValue("$details", details);
        command.Parameters.AddWithValue("$preview", (object?)preview ?? DBNull.Value);
        command.Parameters.AddWithValue("$updated", DateTime.UtcNow.Ticks);
        command.Parameters.AddWithValue("$limit", Math.Clamp((long)limitMegabytes, 1, 16384) * 1024 * 1024);
        command.ExecuteNonQuery();
        transaction.Commit();
    }
}
