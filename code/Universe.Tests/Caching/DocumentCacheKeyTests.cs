using Universe.Builder.Caching;
using Xunit;

namespace Universe.Tests.Caching;

public sealed class DocumentCacheKeyTests
{
    public static TheoryData<object, object> NumericPairs => new()
    {
        { true, false },
        { (byte)1, (byte)2 },
        { (sbyte)1, (sbyte)2 },
        { (short)1, (short)2 },
        { (ushort)1, (ushort)2 },
        { 1, 2 },
        { 1u, 2u },
        { 1L, 2L },
        { 1UL, 2UL },
        { 1f, 2f },
        { 1d, 2d },
        { 1m, 2m }
    };

    [Theory]
    [MemberData(nameof(NumericPairs), DisableDiscoveryEnumeration = true)]
    public void QueryKey_IsStableAndValueSensitive(object value, object other)
    {
        DocumentCache cache = new(new());

        Assert.Equal(Key(cache, value), Key(cache, value));
        Assert.NotEqual(Key(cache, value), Key(cache, other));
    }

    [Fact]
    public void QueryKey_DistinguishesNumericTypesAndNull()
    {
        DocumentCache cache = new(new());
        object[] values = [null, 1, 1L, 1u, (short)1, 1d, 1m];

        Assert.Equal(values.Length, values.Select(value => Key(cache, value)).Distinct().Count());
    }

    [Fact]
    public void QueryKey_UnsupportedParameterType_IsNotCached()
        => Assert.Throws<NotSupportedException>(() => Key(new(new()), Guid.Empty));

    private static DocumentCacheKey Key(DocumentCache cache, object value)
        => cache.CreateQueryKey("client", "db", "container", typeof(string), typeof(string), "SELECT * FROM c WHERE c.a = @a", [("@a", value)]);
}
