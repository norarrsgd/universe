using Universe.Builder.Strategies;
using Universe.Builder.Strategies.Storage;
using Universe.Tests.Helpers;
using Xunit;

namespace Universe.Tests.Tuner;

public sealed class QueryTunerShutdownTests
{
    [Fact]
    public void Dispose_FaultedPersistence_StillDisposesStorage()
    {
        ScriptedStorage storage = new(() => Task.FromException(new ArgumentException("unexpected")));
        QueryTuner tuner = new(storage);
        tuner.RecordExecution(TestStatisticsFactory.Create());

        tuner.Dispose();

        Assert.True(storage.Disposed);
    }

    [Fact]
    public void Dispose_HungPersistence_TimesOutAndStillDisposesStorage()
    {
        TaskCompletionSource never = new();
        ScriptedStorage storage = new(() => never.Task);
        QueryTuner tuner = new(storage);
        tuner.RecordExecution(TestStatisticsFactory.Create());

        tuner.Dispose();

        Assert.True(storage.Disposed);
        never.SetResult();
    }

    private sealed class ScriptedStorage(Func<Task> save) : IQueryStatisticsStorage, IDisposable
    {
        public bool Disposed { get; private set; }

        Task IQueryStatisticsStorage.SaveAsync(QueryExecutionStatistics stats) => save();
        Task<IList<QueryExecutionStatistics>> IQueryStatisticsStorage.LoadRecentAsync(int count)
            => Task.FromResult<IList<QueryExecutionStatistics>>([]);
        Task<IList<QueryExecutionStatistics>> IQueryStatisticsStorage.GetByQueryHashAsync(string queryHash, TimeSpan window)
            => Task.FromResult<IList<QueryExecutionStatistics>>([]);
        Task IQueryStatisticsStorage.ClearOldAsync(TimeSpan olderThan) => Task.CompletedTask;
        void IDisposable.Dispose() => Disposed = true;
    }
}
