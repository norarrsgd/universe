using System.Reflection;
using Microsoft.Data.Sqlite;
using Universe.Builder.Strategies;
using Universe.Builder.Strategies.Storage;
using Universe.Exception;
using Universe.Tests.Helpers;
using Xunit;

namespace Universe.Tests.Storage;

public sealed class StorageResilienceTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("universe-storage-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void WithDocumentCache_ByteBudgetOverload_AppliesEverySetting()
    {
        UniverseOptions options = new();

        UniverseOptions returned = options.WithDocumentCache(TimeSpan.FromSeconds(30), 25, false, 512, 4096);

        Assert.Same(options, returned);
        Assert.Equal(TimeSpan.FromSeconds(30), options.DocumentCache.TimeToLive);
        Assert.Equal(25, options.DocumentCache.MaxEntries);
        Assert.False(options.DocumentCache.CloneDocuments);
        Assert.Equal(512, options.DocumentCache.MaxEntryBytes);
        Assert.Equal(4096, options.DocumentCache.MaxTotalBytes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Sqlite_RetentionCleanup_RunsOnlyWhenDue(bool cleanupDue)
    {
        using SqliteStatisticsStorage storage = new(Path.Combine(_directory, "retention.db"), retentionDays: 1, batchSize: 1, flushIntervalSeconds: 60);
        if (cleanupDue)
            Field("_lastCleanup").SetValue(storage, DateTime.UtcNow.AddHours(-2));

        await storage.SaveAsync(TestStatisticsFactory.Create(queryHash: "expired", timestamp: DateTime.UtcNow.AddDays(-3)));
        IList<QueryExecutionStatistics> loaded = await storage.LoadRecentAsync(10);

        Assert.Equal(cleanupDue ? 0 : 1, loaded.Count);
    }

    [Fact]
    public async Task Sqlite_PersistentFlushFailure_DropsBatchWithoutThrowing()
    {
        string path = Path.Combine(_directory, "broken.db");
        using SqliteStatisticsStorage storage = new(path, batchSize: 1, flushIntervalSeconds: 60);
        using (SqliteConnection connection = new($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "DROP TABLE query_statistics";
            command.ExecuteNonQuery();
        }

        await storage.SaveAsync(TestStatisticsFactory.Create());

        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (storage.DroppedWriteCount == 0 && DateTime.UtcNow < deadline)
            await Task.Delay(10, TestContext.Current.CancellationToken);
        Assert.Equal(1, storage.DroppedWriteCount);
    }

    [Fact]
    public void Sqlite_CorruptDatabase_FailsConstruction()
    {
        string path = Path.Combine(_directory, "corrupt.db");
        File.WriteAllText(path, new string('x', 4096));

        Assert.Throws<SqliteException>(() => new SqliteStatisticsStorage(path));
    }

    [Fact]
    public async Task File_UnwritableTarget_IsSwallowedAndStorageRecovers()
    {
        string path = Path.Combine(_directory, "blocked.json");
        Directory.CreateDirectory(path);
        using FileStatisticsStorage storage = new(path);

        await storage.SaveAsync(TestStatisticsFactory.Create(queryHash: "lost"));
        Assert.Empty(await storage.LoadRecentAsync(10));

        Directory.Delete(path);
        await storage.SaveAsync(TestStatisticsFactory.Create(queryHash: "kept"));
        Assert.Equal("kept", Assert.Single(await storage.LoadRecentAsync(10)).QueryHash);
    }

    [Fact]
    public async Task File_MissingDirectory_IsSwallowed()
    {
        string folder = Path.Combine(_directory, "removed");
        using FileStatisticsStorage storage = new(Path.Combine(folder, "stats.json"));
        Directory.Delete(folder);

        await storage.SaveAsync(TestStatisticsFactory.Create());

        Assert.Empty(await storage.LoadRecentAsync(10));
    }

    [Fact]
    public async Task File_UnserializableHints_AreSwallowed()
    {
        using FileStatisticsStorage storage = new(Path.Combine(_directory, "cycle.json"));
        Dictionary<string, object> cycle = [];
        cycle["self"] = cycle;

        await storage.SaveAsync(TestStatisticsFactory.Create(hintsUsed: cycle));

        Assert.Empty(await storage.LoadRecentAsync(10));
    }

    [Fact]
    public async Task File_PeriodicFlush_PersistsWithoutAReadOrDispose()
    {
        string path = Path.Combine(_directory, "periodic.json");
        using FileStatisticsStorage storage = new(path);

        await storage.SaveAsync(TestStatisticsFactory.Create(queryHash: "periodic"));

        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (!File.Exists(path) && DateTime.UtcNow < deadline)
            await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public async Task File_AfterDispose_SaveIsIgnored()
    {
        string path = Path.Combine(_directory, "disposed.json");
        FileStatisticsStorage storage = new(path);
        await storage.SaveAsync(TestStatisticsFactory.Create(queryHash: "before"));
        storage.Dispose();
        storage.Dispose();

        await storage.SaveAsync(TestStatisticsFactory.Create(queryHash: "after"));

        string json = await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);
        Assert.Contains("before", json);
        Assert.DoesNotContain("after", json);
    }

    [Fact]
    public async Task File_StalledWriter_DisposeTimesOutInsteadOfHanging()
    {
        string path = Path.Combine(_directory, "stalled.json");
        FileStatisticsStorage storage = new(path);
        SemaphoreSlim gate = (SemaphoreSlim)typeof(FileStatisticsStorage)
            .GetField("_lock", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(storage)!;
        await gate.WaitAsync(TestContext.Current.CancellationToken);
        await storage.SaveAsync(TestStatisticsFactory.Create());
        Task writer = (Task)typeof(FileStatisticsStorage)
            .GetField("_writerTask", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(storage)!;

        storage.Dispose();

        Assert.False(writer.IsCompleted);
        gate.Release();
        await writer.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void SecureFile_ParentDirectoryMissing_FailsClosed()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix permission checks only.");

        Assert.Throws<UniverseException>(() => PlatformDetection.CreateOrSecureOwnerOnlyFile(Path.Combine(_directory, "absent", "stats.db")));
    }

    [Fact]
    public void SecureFile_OwnedByAnotherUser_FailsClosed()
    {
        // Never run privileged: chown/chmod would then succeed against the system file.
        Assert.SkipWhen(OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess, "Requires an unprivileged Unix user.");
        string foreignFile = OperatingSystem.IsMacOS() ? "/private/etc/hosts" : "/etc/hosts";

        UniverseException exception = Assert.Throws<UniverseException>(() => PlatformDetection.EnsureOwnerOnlyFile(foreignFile));

        Assert.IsType<UnauthorizedAccessException>(exception.InnerException);
    }

    private static FieldInfo Field(string name)
        => typeof(SqliteStatisticsStorage).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"SqliteStatisticsStorage.{name} was not found.");
}
