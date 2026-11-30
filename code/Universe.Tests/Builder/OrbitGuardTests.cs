using System.Reflection;
using Microsoft.Azure.Cosmos;
using Universe.Attributes;
using Universe.Builder;
using Universe.Builder.Options;
using Universe.Exception;
using Universe.Extensions;
using Universe.Interfaces;
using Universe.Tests.Helpers;
using Xunit;

namespace Universe.Tests.Builder;

public sealed class OrbitGuardTests
{
    [Fact]
    public async Task InvalidUsage_IsRejected()
    {
        Assert.Throws<UniverseException>(() => new Orbit<Entity>(null).Top(-1));
        await Assert.ThrowsAsync<UniverseException>(() => new Orbit<Entity>(null).ToListAsync());

        using CosmosClient client = Client();
        using TestGalaxy repository = new(client, new QueryTestContainer());
        IGalaxy<Entity> galaxy = repository;
        await Assert.ThrowsAsync<UniverseException>(() => galaxy.Query().Paged(1).WithHints(new(MaxItemCount: 1)).ToListAsync());
        await Assert.ThrowsAsync<UniverseException>(() => galaxy.Query().Project(p => p.Field("id", "id")).Paged(1).GetAsync<Entity>());
    }

    [Fact]
    public void WithWeights_AddsWeightedSorting()
    {
        Sorting.Option option = Assert.Single(new Orbit<Entity>(null).WithWeights("[2, 1]").Build().sorting);

        Assert.Equal(Sorting.Direction.WEIGHTED, option.Direction);
        Assert.Equal("[2, 1]", option.Column);
    }

    [Fact]
    public void GenerateQuery_ReturnsSqlWithoutExecuting()
    {
        using CosmosClient client = Client();
        QueryTestContainer container = new();
        using TestGalaxy repository = new(client, container);

        ((IGalaxy<Entity>)repository).Query().Select("id").GenerateQuery();

        Assert.Equal(0, container.QueryCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetAsyncGeneric_WithoutProjection_ReturnsFirstMatch(bool withConsistency)
    {
        using CosmosClient client = Client();
        QueryTestContainer container = new() { QueryItems = [new Entity { id = "match" }] };
        using TestGalaxy repository = new(client, container);
        Orbit<Entity> query = ((IGalaxy<Entity>)repository).Query().Select("id").Cluster(c => c.Eq("id", "match"));
        if (withConsistency)
            query.WithConsistency(ConsistencyLevel.Eventual);

        (_, Entity result) = await query.GetAsync<Entity>();

        Assert.Equal("match", result.id);
        Assert.Contains("c[\"id\"]", container.LastQuery.QueryText);
        Assert.Equal(withConsistency ? ConsistencyLevel.Eventual : null, container.LastQueryOptions?.ConsistencyLevel);
    }

    private static CosmosClient Client() => new("https://localhost:8081", Convert.ToBase64String(new byte[64]));

    private sealed class TestGalaxy : Galaxy<Entity>
    {
        public TestGalaxy(CosmosClient client, Container container)
            : base(client, "db", "container", typeof(Entity).BuildPartitionKey(), new UniverseOptions().WithAutoProvisioning(false))
            => typeof(GalaxyCore).GetField("_container", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(this, container);
    }

    private sealed record Entity : CosmicEntity
    {
        [PartitionKey]
        public string Tenant { get; init; } = "tenant";
    }
}
