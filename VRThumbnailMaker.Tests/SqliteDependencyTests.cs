using Microsoft.Data.Sqlite;

namespace VRThumbnailMaker.Tests;

public sealed class SqliteDependencyTests
{
    [Fact]
    public void NativeBundleSupportsInMemoryQueryOnX64()
    {
        Assert.True(Environment.Is64BitProcess);
        SQLitePCL.Batteries_V2.Init();

        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT sqlite_version()";
        Assert.True(Version.TryParse(Assert.IsType<string>(command.ExecuteScalar()), out _));
    }
}
