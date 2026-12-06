using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Azure.Cosmos;
using Universe.Builder.Caching;
using Universe.Builder.Options;
using Universe.Attributes;
using Universe.Extensions;
using Universe.Interfaces;
using Universe.Response;
using Universe.Tests.Helpers;
using Xunit;

namespace Universe.Tests.Caching;

public sealed class DocumentCacheRepositoryTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Create_WithoutExposedSerializer_FillsPointCacheFromRead(bool cloneDocuments)
    {
        QueryTestContainer container = new() { ReadItemResult = Entity("persisted") };
        using CosmosClient client = new CosmosClientWithoutExposedSerializer(container);
        using TestGalaxy repository = new(
            container,
            new UniverseOptions().WithAutoProvisioning(false).WithDocumentCache(cloneDocuments: cloneDocuments),
            client: client);
        CacheEntity submitted = Entity("submitted");

        await repository.CreateEntity(submitted);
        (Gravity first, CacheEntity stored) = await repository.PointGet(submitted.id, submitted.TenantId);
        (Gravity second, CacheEntity cached) = await repository.PointGet(submitted.id, submitted.TenantId);

        Assert.Equal(1, container.ReadItemCalls);
        Assert.Equal(9.5, first.RU);
        Assert.Equal("persisted", stored.Name);
        Assert.Equal(0, second.RU);
        Assert.Equal(stored.Name, cached.Name);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Create_SerializerOmission_IsHonoredByCache(bool cloneDocuments, bool useCustomSerializer)
    {
        QueryTestContainer container = new();
        CacheEntity submitted = Entity("created");
        submitted.TransientSecret = "cache-must-not-return-this";
        using CosmosClient client = CreateClient(serializer: useCustomSerializer ? new OmitTransientSecretSerializer() : null);
        using TestGalaxy repository = new(
            container,
            new UniverseOptions().WithAutoProvisioning(false).WithDocumentCache(cloneDocuments: cloneDocuments),
            client: client);

        await repository.CreateEntity(submitted);
        (Gravity gravity, CacheEntity cached) = await repository.PointGet(submitted.id, submitted.TenantId);

        Assert.Equal(0, gravity.RU);
        Assert.Null(cached.TransientSecret);
        Assert.Equal(0, container.ReadItemCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueryGet_AnonymousAuthorizationFilter_DoesNotReturnAnotherUsersDocument(bool projected)
    {
        QueryTestContainer container = new() { QueryItems = projected ? [new CacheProjection { Name = "alice-private" }] : [Entity("alice-private")] };
        using TestGalaxy repo = new(container, new UniverseOptions().WithAutoProvisioning(false).WithDocumentCache());
        IGalaxy<CacheEntity> galaxy = repo;
        Cluster[] alice = [new([new("shares", new { userId = "alice" }, Operator: Q.Operator.In) { PartialMatch = true }])];
        Cluster[] bob = [new([new("shares", new { userId = "bob" }, Operator: Q.Operator.In) { PartialMatch = true }])];
        if (projected)
        {
            await galaxy.Get<CacheProjection>(alice, ["Name"]);
            container.QueryItems = [new CacheProjection { Name = "bob-private" }];
            (Gravity gravity, CacheProjection result) = await galaxy.Get<CacheProjection>(bob, ["Name"]);
            Assert.Equal("bob-private", result.Name);
            Assert.Equal(7.25, gravity.RU);
        }
        else
        {
            await galaxy.Get(alice);
            container.QueryItems = [Entity("bob-private")];
            (Gravity gravity, CacheEntity result) = await galaxy.Get(bob);
            Assert.Equal("bob-private", result.Name);
            Assert.Equal(7.25, gravity.RU);
        }

        Assert.Equal(2, container.QueryCalls);
    }

    [Fact]
    public async Task QueryGet_ComplexParameter_BypassesCacheReadsAndWrites()
    {
        QueryTestContainer container = new() { QueryItems = [Entity("first")] };
        using TestGalaxy repo = new(container, new UniverseOptions().WithAutoProvisioning(false).WithDocumentCache());
        IGalaxy<CacheEntity> galaxy = repo;
        Cluster[] clusters = [new([new("shares", new { userId = "alice" }, Operator: Q.Operator.In) { PartialMatch = true }])];
        await galaxy.Get(clusters);
        container.QueryItems = [Entity("changed")];

        (Gravity gravity, CacheEntity result) = await galaxy.Get(clusters);

        Assert.Equal("changed", result.Name);
        Assert.Equal(7.25, gravity.RU);
        Assert.Equal(2, container.QueryCalls);
    }

    [Fact]
    public async Task QueryGet_OverBudgetScalar_BypassesCacheWithoutRejectingQuery()
    {
        QueryTestContainer container = new() { QueryItems = [Entity("first")] };
        using TestGalaxy repo = new(container, new UniverseOptions().WithAutoProvisioning(false).WithDocumentCache());
        string oversized = new('a', DocumentCache.MaxQueryParameterSignatureBytes);
        await repo.QueryGet(oversized);
        container.QueryItems = [Entity("changed")];

        (Gravity gravity, CacheEntity result) = await repo.QueryGet(oversized);

        Assert.Equal("changed", result.Name);
        Assert.Equal(7.25, gravity.RU);
        Assert.Equal(2, container.QueryCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadFill_OverlappingModify_DoesNotRestoreOldDocument(bool query)
    {
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        QueryTestContainer container = new() { ReadItemResult = Entity("before"), QueryItems = [Entity("before")], ReplaceItemResult = Entity("after") };
        if (query)
            container.QueryReadGate = release.Task;
        else
            container.PointReadGate = release.Task;
        using TestGalaxy repository = new(container, new UniverseOptions().WithAutoProvisioning(false).WithDocumentCache());
        Task<(Gravity, CacheEntity)> staleRead = query ? repository.QueryGet("same") : repository.PointGet("id-1", "tenant-1");
        Assert.Equal(1, query ? container.QueryCalls : container.ReadItemCalls);
        await repository.ModifyEntity(Entity("after"));
        release.SetResult();
        await staleRead;
        container.QueryItems = [Entity("after")];
        container.ReadItemResult = Entity("after");

        (_, CacheEntity result) = query ? await repository.QueryGet("same") : await repository.PointGet("id-1", "tenant-1");

        Assert.Equal("after", result.Name);
        Assert.Equal(query ? 2 : 1, query ? container.QueryCalls : container.ReadItemCalls);
    }

    [Fact]
    public async Task QueryGet_QuotedAtFields_ExecuteDifferentPredicates()
    {
        QueryTestContainer container = new() { QueryItems = [Entity("first")] };
        using TestGalaxy repo = new(container, new UniverseOptions().WithAutoProvisioning(false).WithDocumentCache());
        IGalaxy<CacheEntity> galaxy = repo;
        await galaxy.Get([new([new("access@a", true)])]);
        container.QueryItems = [Entity("second")];

        (Gravity gravity, CacheEntity result) = await galaxy.Get([new([new("access@b", true)])]);

        Assert.Equal("second", result.Name);
        Assert.Equal(7.25, gravity.RU);
        Assert.Equal(2, container.QueryCalls);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task PointGet_DifferentClients_DoNotShareDocumentsOrETags(bool differentAccount, bool arrayPartitionKey)
    {
        using CosmosClient firstClient = CreateClient();
        using CosmosClient secondClient = CreateClient(differentAccount ? "https://other-account:8081" : "https://localhost:8081");
        UniverseOptions options = new UniverseOptions().WithAutoProvisioning(false).WithDocumentCache();
        QueryTestContainer firstContainer = new() { ReadItemResult = Entity("private-first"), ETag = "first-etag" };
        QueryTestContainer secondContainer = new() { ReadItemResult = Entity("private-second"), ETag = "second-etag" };
        using TestGalaxy first = new(firstContainer, options, client: firstClient);
        using TestGalaxy second = new(secondContainer, options, client: secondClient);

        await first.PointGet("id-1", "tenant-1");
        (Gravity gravity, CacheEntity result) = arrayPartitionKey
            ? await second.PointGetArray("id-1", ["tenant-1"])
            : await second.PointGet("id-1", "tenant-1");

        Assert.Equal("private-second", result.Name);
        Assert.Equal("second-etag", gravity.ETag);
        Assert.Equal(9.5, gravity.RU);
        Assert.Equal(1, secondContainer.ReadItemCalls);
    }

    [Fact]
    public async Task PointGet_DifferentClient_StillEnforcesContainerAuthorization()
    {
        UniverseOptions options = new UniverseOptions().WithAutoProvisioning(false).WithDocumentCache();
        using TestGalaxy first = new(new() { ReadItemResult = Entity("private") }, options);
        QueryTestContainer denied = new() { ReadException = new CosmosException("Forbidden", HttpStatusCode.Forbidden, 0, "test", 0) };
        using TestGalaxy second = new(denied, options);
        await first.PointGet("id-1", "tenant-1");

        var exception = await Assert.ThrowsAsync<Universe.Exception.UniverseException>(() => second.PointGet("id-1", "tenant-1"));

        Assert.IsType<CosmosException>(exception.InnerException);
        Assert.Equal(1, denied.ReadItemCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueryGet_DifferentClients_DoNotShareResults(bool projected)
    {
        UniverseOptions options = new UniverseOptions().WithAutoProvisioning(false).WithDocumentCache();
        QueryTestContainer firstContainer = new() { QueryItems = projected ? [new CacheProjection { Name = "first" }] : [Entity("first")] };
        QueryTestContainer secondContainer = new() { QueryItems = projected ? [new CacheProjection { Name = "second" }] : [Entity("second")] };
        using TestGalaxy first = new(firstContainer, options);
        using TestGalaxy second = new(secondContainer, options);

        if (projected)
        {
            await first.QueryGetProjection();
            (Gravity gravity, CacheProjection result) = await second.QueryGetProjection();
            Assert.Equal("second", result.Name);
            Assert.Equal(7.25, gravity.RU);
        }
        else
        {
            await first.QueryGet("same-name");
            (Gravity gravity, CacheEntity result) = await second.QueryGet("same-name");
            Assert.Equal("second", result.Name);
            Assert.Equal(7.25, gravity.RU);
        }

        Assert.Equal(1, secondContainer.QueryCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Modify_ScopesSharedHitsAndInvalidationToClient(bool sameClient)
    {
        using CosmosClient firstClient = CreateClient();
        using CosmosClient otherClient = CreateClient();
        UniverseOptions options = new UniverseOptions().WithAutoProvisioning(false).WithDocumentCache();
        QueryTestContainer firstContainer = new() { ReadItemResult = Entity("first"), QueryItems = [Entity("first")], ReplaceItemResult = Entity("updated") };
        QueryTestContainer secondContainer = new() { ReadItemResult = Entity("second"), QueryItems = [Entity("second")] };
        using TestGalaxy first = new(firstContainer, options, client: firstClient);
        using TestGalaxy second = new(secondContainer, options, client: sameClient ? firstClient : otherClient);
        await first.PointGet("id-1", "tenant-1");
        await first.QueryGet("same-name");
        await second.PointGet("id-1", "tenant-1");
        await second.QueryGet("same-name");
        Assert.Equal(sameClient ? 0 : 1, secondContainer.ReadItemCalls);
        Assert.Equal(sameClient ? 0 : 1, secondContainer.QueryCalls);

        await first.ModifyEntity(Entity("updated"));
        secondContainer.QueryItems = [Entity("query-after-write")];
        (Gravity pointGravity, CacheEntity point) = await second.PointGet("id-1", "tenant-1");
        (Gravity queryGravity, CacheEntity query) = await second.QueryGet("same-name");

        Assert.Equal(sameClient ? "updated" : "second", point.Name);
        Assert.Equal(0, pointGravity.RU);
        Assert.Equal(sameClient ? "query-after-write" : "second", query.Name);
        Assert.Equal(sameClient ? 7.25 : 0, queryGravity.RU);
    }

    private static CacheEntity Entity(string name) => new() { id = "id-1", TenantId = "tenant-1", Name = name };

    private static CosmosClient CreateClient(string endpoint = "https://localhost:8081", CosmosSerializer serializer = null)
        => new(endpoint, Convert.ToBase64String(new byte[64]), new CosmosClientOptions
        {
            AllowBulkExecution = true,
            Serializer = serializer
        });

    [Fact]
    public async Task PointGet_CacheDisabled_ReadsContainerEveryTime()
    {
        QueryTestContainer container = new()
        {
            ReadItemResult = new CacheEntity { id = "id-1", TenantId = "tenant-1", Name = "from-cosmos" }
        };
        TestGalaxy repo = new(container, new UniverseOptions().WithAutoProvisioning(false));

        (_, CacheEntity first) = await repo.PointGet("id-1", "tenant-1");
        (_, CacheEntity second) = await repo.PointGet("id-1", "tenant-1");

        Assert.Equal("from-cosmos", first.Name);
        Assert.Equal("from-cosmos", second.Name);
        Assert.Equal(2, container.ReadItemCalls);
    }

    [Fact]
    public async Task PointGet_CacheEnabled_ReturnsSecondReadFromCache()
    {
        QueryTestContainer container = new()
        {
            ReadItemResult = new CacheEntity { id = "id-1", TenantId = "tenant-1", Name = "from-cosmos" }
        };
        TestGalaxy repo = new(container, new UniverseOptions().WithAutoProvisioning(false).WithDocumentCache());

        (Gravity firstGravity, CacheEntity first) = await repo.PointGet("id-1", "tenant-1");
        first.Name = "caller-mutation";
        (Gravity secondGravity, CacheEntity second) = await repo.PointGet("id-1", "tenant-1");

        Assert.Equal(9.5, firstGravity.RU);
        Assert.Equal(0, secondGravity.RU);
        Assert.Equal("from-cosmos", second.Name);
        Assert.Equal(1, container.ReadItemCalls);
    }

    [Fact]
    public async Task PointGet_CacheEnabled_PreservesETag()
    {
        QueryTestContainer container = new()
        {
            ReadItemResult = new CacheEntity { id = "id-1", TenantId = "tenant-1", Name = "from-cosmos" }
        };
        TestGalaxy repo = new(container, new UniverseOptions().WithAutoProvisioning(false).WithDocumentCache());

        (Gravity firstGravity, _) = await repo.PointGet("id-1", "tenant-1");
        (Gravity cachedGravity, _) = await repo.PointGet("id-1", "tenant-1");

        Assert.Equal("fake-etag", firstGravity.ETag);
        Assert.Equal("fake-etag", cachedGravity.ETag);
    }

    [Fact]
    public async Task QueryGet_CacheEnabled_UsesStableKeyAcrossGeneratedCatalystIds()
    {
        QueryTestContainer container = new()
        {
            QueryItems = [new CacheEntity { id = "id-1", TenantId = "tenant-1", Name = "from-cosmos" }]
        };
        TestGalaxy repo = new(container, new UniverseOptions().WithAutoProvisioning(false).WithDocumentCache());

        (Gravity firstGravity, CacheEntity first) = await repo.QueryGet("same-name");
        (Gravity secondGravity, CacheEntity second) = await repo.QueryGet("same-name");

        Assert.Equal(7.25, firstGravity.RU);
        Assert.Equal(0, secondGravity.RU);
        Assert.Equal("from-cosmos", first.Name);
        Assert.Equal("from-cosmos", second.Name);
        Assert.Equal(1, container.QueryCalls);
    }

    [Fact]
    public async Task QueryGet_CacheHit_PreservesRecordedQueryDetails()
    {
        QueryTestContainer container = new()
        {
            QueryItems = [new CacheEntity { id = "id-1", TenantId = "tenant-1", Name = "from-cosmos" }]
        };
        TestGalaxy repo = new(container, new UniverseOptions().WithAutoProvisioning(false).WithDocumentCache(), recordQueries: true);

        await repo.QueryGet("same-name");
        (Gravity secondGravity, _) = await repo.QueryGet("same-name");

        Assert.Equal(0, secondGravity.RU);
        Assert.StartsWith("SELECT", secondGravity.Query.Text);
        Assert.NotEmpty(secondGravity.Query.Parameters);
        Assert.Equal(1, container.QueryCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Modify_WithoutExposedSerializer_CachesOnlyPersistedResult(bool returnsContent)
    {
        QueryTestContainer container = new()
        {
            ReadItemResult = new CacheEntity { id = "id-1", TenantId = "tenant-1", Name = "before" },
            ReplaceItemResult = returnsContent ? Entity("persisted") : null
        };
        using CosmosClient client = new CosmosClientWithoutExposedSerializer(container);
        using TestGalaxy repo = new(container, new UniverseOptions().WithAutoProvisioning(false).WithDocumentCache(), client: client);

        await repo.PointGet("id-1", "tenant-1");
        await repo.ModifyEntity(Entity("submitted"));
        container.ReadItemResult = Entity("persisted");
        (Gravity gravity, CacheEntity cached) = await repo.PointGet("id-1", "tenant-1");

        Assert.Equal("persisted", cached.Name);
        Assert.Equal(returnsContent ? 0 : 9.5, gravity.RU);
        Assert.Equal(returnsContent ? 1 : 2, container.ReadItemCalls);
    }

    [Fact]
    public async Task Modify_ClearsSingleQueryCacheForRepositoryScope()
    {
        QueryTestContainer container = new()
        {
            QueryItems = [new CacheEntity { id = "id-1", TenantId = "tenant-1", Name = "before" }],
            ReplaceItemResult = new CacheEntity { id = "id-1", TenantId = "tenant-1", Name = "after" }
        };
        TestGalaxy repo = new(container, new UniverseOptions().WithAutoProvisioning(false).WithDocumentCache());

        await repo.QueryGet("same-name");
        await repo.QueryGet("same-name");
        await repo.ModifyEntity(new CacheEntity { id = "id-1", TenantId = "tenant-1", Name = "after" });
        container.QueryItems = [new CacheEntity { id = "id-1", TenantId = "tenant-1", Name = "after" }];
        (_, CacheEntity afterInvalidation) = await repo.QueryGet("same-name");

        Assert.Equal("after", afterInvalidation.Name);
        Assert.Equal(2, container.QueryCalls);
    }

    [Fact]
    public async Task Remove_InvalidatesPointReadCache()
    {
        QueryTestContainer container = new()
        {
            ReadItemResult = new CacheEntity { id = "id-1", TenantId = "tenant-1", Name = "before" }
        };
        TestGalaxy repo = new(container, new UniverseOptions().WithAutoProvisioning(false).WithDocumentCache());

        await repo.PointGet("id-1", "tenant-1");
        await repo.RemoveEntity("id-1", "tenant-1");
        container.ReadItemResult = new CacheEntity { id = "id-1", TenantId = "tenant-1", Name = "after" };
        (_, CacheEntity afterInvalidation) = await repo.PointGet("id-1", "tenant-1");

        Assert.Equal("after", afterInvalidation.Name);
        Assert.Equal(2, container.ReadItemCalls);
    }

    private sealed class TestGalaxy : Galaxy<CacheEntity>
    {
        public TestGalaxy(QueryTestContainer container, UniverseOptions options, bool recordQueries = false, CosmosClient client = null)
            : base(client ?? CreateClient(), "database", "container", typeof(CacheEntity).BuildPartitionKey(), options, recordQueries)
        {
            typeof(GalaxyCore)
                .GetField("_container", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(this, container);
        }

        public Task<(Gravity, CacheEntity)> PointGet(string id, string tenantId)
            => ((IGalaxyBasic<CacheEntity>)this).Get(id, tenantId);

        public Task<(Gravity, CacheEntity)> PointGetArray(string id, string[] partitionKeys)
            => ((IGalaxyBasic<CacheEntity>)this).Get(id, partitionKeys);

        public Task<(Gravity, CacheProjection)> QueryGetProjection()
            => ((IGalaxy<CacheEntity>)this).Get<CacheProjection>(null, ["Name"]);

        public Task<(Gravity, CacheEntity)> QueryGet(string name)
            => ((IGalaxy<CacheEntity>)this).Get([new([new("Name", name)])]);

        public Task<(Gravity, CacheEntity)> ModifyEntity(CacheEntity entity)
            => ((IGalaxyBasic<CacheEntity>)this).Modify(entity);

        public Task<(Gravity, string)> CreateEntity(CacheEntity entity)
            => ((IGalaxyBasic<CacheEntity>)this).Create(entity);

        public Task<Gravity> RemoveEntity(string id, string tenantId)
            => ((IGalaxyBasic<CacheEntity>)this).Remove(id, tenantId);

    }

    private sealed record CacheProjection
    {
        public string Name { get; set; }
    }

    private sealed record CacheEntity : CosmicEntity
    {
        [PartitionKey]
        public string TenantId { get; set; }

        public string Name { get; set; }

        [Newtonsoft.Json.JsonIgnore]
        public string TransientSecret { get; set; }
    }

    private sealed class OmitTransientSecretSerializer : CosmosSerializer
    {
        public override T FromStream<T>(Stream stream)
        {
            using (stream)
                return JsonSerializer.Deserialize<T>(stream);
        }

        public override Stream ToStream<T>(T input)
        {
            JsonNode node = JsonSerializer.SerializeToNode(input, typeof(T));
            if (node is JsonObject document)
                document.Remove(nameof(CacheEntity.TransientSecret));

            MemoryStream stream = new();
            using (Utf8JsonWriter writer = new(stream))
            {
                if (node is null)
                    writer.WriteNullValue();
                else
                    node.WriteTo(writer);
            }
            stream.Position = 0;
            return stream;
        }
    }

}
