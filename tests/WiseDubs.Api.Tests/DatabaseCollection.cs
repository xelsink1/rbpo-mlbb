using Xunit;

namespace WiseDubs.Api.Tests;

// PostgreSQL tests share one database and must not run in parallel.
[CollectionDefinition("DatabaseSuite", DisableParallelization = true)]
public sealed class DatabaseCollection : ICollectionFixture<BookingDatabaseFixture>
{
}

public sealed class BookingDatabaseFixture : IDisposable
{
    public AuthApp App { get; } = new();

    public void Dispose() => App.Dispose();
}
