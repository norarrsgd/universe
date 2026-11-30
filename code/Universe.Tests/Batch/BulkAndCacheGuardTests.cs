using System.Reflection;
using System.Text.Json;
using Microsoft.Azure.Cosmos;
using Universe.Attributes;
using Universe.Builder.Caching;
using Universe.Builder.Options;
using Universe.Exception;
using Universe.Extensions;
using Universe.Interfaces;
using Universe.Tests.Helpers;
using Xunit;

namespace Universe.Tests.Batch;

public sealed class BulkAndCacheGuardTests
{
    [Fact]
    public async Task Bulk_UnexpectedChunkFailure_IsRethrownUnchanged()
    {
        using CosmosClient client = Client();
        InMemoryCosmosContainer<Entity> container = new();
        InvalidOperationException failure = new("boom");
        container.FailNextExecution(failure);
        using TestGalaxy repository = new(client, container, new UniverseOptions().WithAutoProvisioning(false));

        InvalidOperationException thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => ((IGalaxyBasic<Entity>)repository).Bulk()
            .Create(new() { id = "one" })
            .ExecuteAsync(cancellationToken: TestContext.Current.CancellationToken));

        Assert.Same(failure, thrown);
    }

    [Fact]
    public async Task Bulk_NullOptionsOnInternalPath_AreRejected()
    {
        using CosmosClient client = Client();
        using TestGalaxy repository = new(client, new InMemoryCosmosContainer<Entity>(), new UniverseOptions().WithAutoProvisioning(false));
        BatchOperation<Entity>[] operations = [BatchOperation<Entity>.Delete(0, "one", ["tenant"], null)];

        UniverseException exception = await Assert.ThrowsAsync<UniverseException>(() => repository.ExecuteBulkAsync(operations, null, TestContext.Current.CancellationToken));

        Assert.Equal("Bulk execution options are required.", exception.Message);
    }

    [Fact]
    public async Task Bulk_Delete_RemovesItemAndValidatesPartitionKeys()
    {
        using CosmosClient client = Client();
        InMemoryCosmosContainer<Entity> container = new();
        Entity seeded = new() { id = "one" };
        container.Seed(seeded);
        using TestGalaxy repository = new(client, container, new UniverseOptions().WithAutoProvisioning(false));
        BulkBatch<Entity> batch = ((IGalaxyBasic<Entity>)repository).Bulk();
        Assert.Throws<UniverseException>(() => batch.Delete("one", []));
        Assert.Throws<UniverseException>(() => batch.Delete("one", [" "]));

        BulkExecutionResult<Entity> result = await batch.Delete("one", ["tenant"]).ExecuteAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded);
        Assert.Null(container.Find(seeded));
    }

    [Fact]
    public async Task Bulk_Replace_UpdatesSeededItem()
    {
        using CosmosClient client = Client();
        InMemoryCosmosContainer<Entity> container = new();
        Entity seeded = new() { id = "one" };
        container.Seed(seeded);
        using TestGalaxy repository = new(client, container, new UniverseOptions().WithAutoProvisioning(false));

        BulkExecutionResult<Entity> result = await ((IGalaxyBasic<Entity>)repository).Bulk()
            .Replace(seeded with { Note = "updated" })
            .ExecuteAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded);
        Assert.Equal("updated", container.Find(seeded)?.Model.Note);
    }

    [Fact]
    public async Task Bulk_Patch_QueuesAndExecutesAgainstSeededItem()
    {
        using CosmosClient client = Client();
        InMemoryCosmosContainer<Entity> container = new();
        Entity seeded = new() { id = "one" };
        container.Seed(seeded);
        using TestGalaxy repository = new(client, container, new UniverseOptions().WithAutoProvisioning(false));

        BulkExecutionResult<Entity> result = await ((IGalaxyBasic<Entity>)repository).Bulk()
            .Patch("one", ["tenant"], patch => patch.Set(entity => entity.Note, "patched"))
            .ExecuteAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded);
        Assert.Single(container.Executions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Remove_InvalidatesCachedPointRead(bool partitionKeyArray)
    {
        using CosmosClient client = Client();
        QueryTestContainer container = new() { ReadItemResult = new Entity { id = "one" } };
        using TestGalaxy repository = new(client, container, new UniverseOptions().WithAutoProvisioning(false).WithDocumentCache());
        IGalaxyBasic<Entity> galaxy = repository;
        await galaxy.Get("one", "tenant");
        await galaxy.Get("one", "tenant");
        Assert.Equal(1, container.ReadItemCalls);

        if (partitionKeyArray)
            await galaxy.Remove("one", ["tenant"]);
        else
            await galaxy.Remove("one", "tenant");
        await galaxy.Get("one", "tenant");

        Assert.Equal(2, container.ReadItemCalls);
    }

    [Fact]
    public void Cache_EntryThatCannotBeCloned_IsEvicted()
    {
        DocumentCache cache = new(new());
        DocumentCacheKey key = new("key");
        FailingReadSerializer serializer = new();
        cache.Set(key, DocumentCacheOperation.PointRead, "scope", "value", serializer: serializer);
        serializer.Fail = true;

        Assert.False(cache.TryGet(key, out string value));
        Assert.Null(value);
        serializer.Fail = false;
        Assert.False(cache.TryGet(key, out string _));
    }

    private static CosmosClient Client() => new("https://localhost:8081", Convert.ToBase64String(new byte[64]),
        new CosmosClientOptions { Serializer = new UniverseSerializer(JsonNamingPolicy.CamelCase) });

    private sealed class FailingReadSerializer : CosmosSerializer
    {
        public bool Fail { get; set; }

        public override T FromStream<T>(Stream stream)
            => Fail ? throw new InvalidOperationException("unreadable") : JsonSerializer.Deserialize<T>(stream);

        public override Stream ToStream<T>(T input) => new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(input));
    }

    private sealed class TestGalaxy : Galaxy<Entity>
    {
        public TestGalaxy(CosmosClient client, Container container, UniverseOptions options)
            : base(client, "db", "container", typeof(Entity).BuildPartitionKey(), options)
            => typeof(GalaxyCore).GetField("_container", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(this, container);
    }

    private sealed record Entity : CosmicEntity
    {
        [PartitionKey]
        public string TenantId { get; init; } = "tenant";

        public string Note { get; init; }
    }
}
