using Universe.Builder;
using Universe.Builder.Options;
using Universe.Exception;
using Xunit;

namespace Universe.Tests.Builder;

public sealed class QueryRejectionTests : IDisposable
{
    private readonly UniverseBuilder _builder = new();

    public void Dispose() => _builder.Dispose();

    private string Rejection(IReadOnlyList<Cluster> clusters = null, ColumnOptions? options = null, IReadOnlyList<Sorting.Option> sorting = null, IReadOnlyList<string> groups = null)
        => Assert.Throws<UniverseException>(() => _builder.CreateQuery(clusters, options, sorting, groups)).Message;

    private static Cluster[] One(Catalyst catalyst) => [new([catalyst])];

    [Fact]
    public void TooManyShapingFields_AreRejected()
        => Assert.Contains("clusters or shaping fields", Rejection(groups: Enumerable.Repeat("id", 1025).ToArray()));

    [Fact]
    public void OversizedProjection_IsRejected()
    {
        ProjectionBuilder projection = new();
        for (int index = 0; index < 1025; index++)
            projection.Field($"f{index}", "id");

        Assert.Contains("field or nesting budget", Rejection(options: new ColumnOptions(null) { Projection = projection.Build() }));
    }

    [Fact]
    public void OversizedProjectionName_IsRejected()
        => Assert.Contains("output names cannot exceed 255", Rejection(options: new ColumnOptions(null) { Projection = new ProjectionBuilder().Field(new string('a', 256), "id").Build() }));

    [Fact]
    public void BlankNestedProjectionName_IsRejected()
        => Assert.Contains("output names cannot be empty", Rejection(options: new ColumnOptions(null) { Projection = new ProjectionBuilder().Object("o", o => o.Field(" ", "id")).Build() }));

    [Fact]
    public void UnrecognizedProjectionAggregate_IsRejected()
        => Assert.Contains("Unrecognized aggregate", Rejection(options: new ColumnOptions(null) { Projection = new ProjectionBuilder().Aggregate("total", "price", (Q.Aggregate)999).Build() }));

    [Fact]
    public void OversizedRankWeights_AreRejected()
        => Assert.Contains("Rank weights", Rejection(sorting: [new(new string('1', 4097), Sorting.Direction.WEIGHTED)]));

    [Fact]
    public void OversizedCatalystId_IsRejected()
        => Assert.Contains("identifiers cannot exceed 128", Rejection(One(new Catalyst("id", 1) { CatalystId = new string('a', 129) })));

    [Theory]
    [InlineData('a', 4097)]
    [InlineData('é', 2049)]
    public void OversizedFullTextArrayTerm_IsRejected(char character, int length)
        => Assert.Contains("UTF-8 bytes", Rejection(One(new("content", new[] { new string(character, length) }, Operator: Q.Operator.FTContainsAny))));

    [Theory]
    [InlineData('a', 4097)]
    [InlineData('é', 2049)]
    public void OversizedFullTextScalarTerm_IsRejected(char character, int length)
        => Assert.Contains("UTF-8 bytes", Rejection(One(new("content", new string(character, length), Operator: Q.Operator.FTContains))));

    [Theory]
    [InlineData(4097, 1f)]
    [InlineData(2, float.NaN)]
    [InlineData(2, float.PositiveInfinity)]
    public void InvalidVector_IsRejected(int length, float component)
        => Assert.Contains("finite components", Rejection(One(new("vector", Enumerable.Repeat(component, length).ToArray(), Operator: Q.Operator.VectorDistance))));

    [Fact]
    public void OversizedIdentifier_IsRejected()
        => Assert.Contains("maximum identifier length", Rejection(One(new(new string('a', 256), 1))));

    [Fact]
    public void AggregatesWithoutNames_AreRejected()
        => Assert.Contains("Names must not be null or empty", Rejection(options: new(null, Aggregates: [new("price", Q.Aggregate.Sum)])));

    [Fact]
    public void UnrecognizedAggregates_AreRejected()
    {
        Assert.Contains("Unrecognized aggregate", Rejection(options: new(["name"], Aggregates: [new("price", (Q.Aggregate)999)])));
        Assert.Contains("Unrecognized aggregate", Rejection(options: new(null, Join: new("j", "items", null, [new("price", (Q.Aggregate)999)]))));
    }

    [Fact]
    public void RepeatedAggregate_IsEmittedOnce()
    {
        string sql = _builder.CreateQuery(null, new(["name"], Aggregates: [new("price", Q.Aggregate.Sum), new("price", Q.Aggregate.Sum)])).QueryText;

        Assert.Equal(2, sql.Split("SUM(").Length);
    }

    [Theory]
    [InlineData(Q.Aggregate.Sum, "SUM(")]
    [InlineData(Q.Aggregate.Min, "MIN(")]
    [InlineData(Q.Aggregate.Max, "MAX(")]
    [InlineData(Q.Aggregate.Avg, "AVG(")]
    public void JoinAggregate_RendersAgainstJoinAlias(Q.Aggregate aggregate, string function)
    {
        string sql = _builder.CreateQuery(null, new(null, Join: new("j", "items", null, [new("price", aggregate)]))).QueryText;

        Assert.Contains($"{function}j[\"price\"])", sql);
    }

    [Theory]
    [InlineData("SELECT '\\'@a' , @b", "SELECT '\\'@a' , @p")]
    [InlineData("SELECT @ FROM c WHERE c.x = @y", "SELECT @ FROM c WHERE c.x = @p")]
    [InlineData("SELECT 'it''s @a' , @b", "SELECT 'it''s @a' , @p")]
    public void Normalizer_PreservesEscapedLiteralsAndBareAtSigns(string sql, string expected)
        => Assert.Equal(expected, QueryParameterNormalizer.Normalize(sql).Text);

    [Fact]
    public void Comparison_WithParameterOnTheLeft_IsRejected()
        => Assert.Throws<UniverseException>(() => Catalyst.Compare(null, Q.Operator.Eq, QueryOperand.Field("b")));

    [Fact]
    public void RuleViolations_ReportMisappliedModifiers()
    {
        Assert.Contains("IgnoreCase is supported only for string predicates.", new Catalyst("id", 1) { IgnoreCase = true }.RuleViolations());
        Catalyst operands = Catalyst.Compare(QueryOperand.Field("a"), Q.Operator.Eq, QueryOperand.Field("b")) with { Operator = Q.Operator.Like };
        Assert.Contains("Operands support only equality and ordering comparisons.", operands.RuleViolations());
    }
}
