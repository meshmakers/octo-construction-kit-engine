using System.Reflection;
using Meshmakers.Octo.Runtime.Contracts.Secrets;
using Meshmakers.Octo.Runtime.Engine.Blueprints;
using Meshmakers.Octo.Runtime.Engine.Exchange;
using Meshmakers.Octo.Runtime.Engine.Repositories;
using Meshmakers.Octo.Runtime.Engine.Secrets;
using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.Tests.Exchange;

/// <summary>
///     AB#9580: a decimal stored in the database and the double written from it are the same number to every
///     comparer. .NET 11 converts a double to decimal exactly (0.1 becomes 0.1000000000000000055...), which made a
///     stored 0.1m differ from the double 0.1; the comparers and readers that convert go through <c>LegacyNumeric</c>
///     (the blueprint and secret comparers compare floating pairs as doubles and need no conversion).
/// </summary>
public class DecimalDoubleComparisonTests
{
    public static TheoryData<decimal, double> StoredAndWritten => new()
    {
        { 1.23m, 1.23d },
        { 0.1m, 0.1d },
        { 2.675m, 2.675d },
        { -1.005m, -1.005d }
    };

    [Theory]
    [MemberData(nameof(StoredAndWritten))]
    public void SeedValueGuard_StoredDecimalEqualsTheDoubleWrittenFromIt(decimal stored, double written)
    {
        Assert.True(SeedValueGuard.ValuesEqual(stored, written));
        Assert.True(SeedValueGuard.ValuesEqual(written, stored));
        Assert.True(SeedValueGuard.ValuesEqual(stored, (float)written));
    }

    [Fact]
    public void SeedValueGuard_DifferentNumbersStayDifferent()
    {
        Assert.False(SeedValueGuard.ValuesEqual(1.23m, 1.24d));
        Assert.False(SeedValueGuard.ValuesEqual(0.1m, 0.10000001d));
    }

    [Theory]
    [MemberData(nameof(StoredAndWritten))]
    public void NumberRangeReleaseLock_MatchValueMatchesTheStoredDecimal(decimal stored, double written)
    {
        Assert.True(MatchesItem(stored, written));
        Assert.True(MatchesItem(written, stored));
        Assert.False(MatchesItem(stored, written + 0.5));
    }

    [Theory]
    [MemberData(nameof(StoredAndWritten))]
    public void BlueprintEntityComparer_StoredDecimalEqualsTheDoubleWrittenFromIt(decimal stored, double written)
    {
        var method = typeof(BlueprintEntityComparer).GetMethod("NumbersEqual",
            BindingFlags.NonPublic | BindingFlags.Static)!;

        Assert.True((bool)method.Invoke(null, [stored, written])!);
        Assert.True((bool)method.Invoke(null, [written, stored])!);
    }

    [Theory]
    [MemberData(nameof(StoredAndWritten))]
    public void StoredAttributeValueComparer_StoredDecimalEqualsTheDoubleWrittenFromIt(decimal stored, double written)
    {
        Assert.True(StoredAttributeValueComparer.AreEqual(stored, written));
        Assert.True(StoredAttributeValueComparer.AreEqual(written, stored));
    }

    [Theory]
    [InlineData(0.1d, "0.1")]
    [InlineData(2.675d, "2.675")]
    [InlineData(1.23d, "1.23")]
    public void GetAttributeValueOrStandard_DoubleReadAsDecimal_KeepsTheNet10Digits(double stored, string expected)
    {
        var entity = new Meshmakers.Octo.Runtime.Contracts.RepositoryEntities.RtEntity(
            Meshmakers.Octo.Runtime.Engine.Tests.Fixtures.TestCkIds.RtCkSensorTypeId,
            Meshmakers.Octo.ConstructionKit.Contracts.OctoObjectId.GenerateNewId(),
            new Dictionary<string, object?> { ["Value"] = stored, ["Single"] = (float)stored });

        Assert.Equal(decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture),
            entity.GetAttributeValueOrStandard<decimal>("Value"));
        Assert.Equal(decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture),
            entity.GetAttributeValueOrStandard<decimal>("Single"));
    }

    [Theory]
    [InlineData(1, 1L, true)]
    [InlineData(1, 2L, false)]
    public void SecretWriteNormalizer_RecordKeysCompareByValue(object a, object b, bool equal) =>
        Assert.Equal(equal, SecretWriteNormalizer.RecordKeyEquals(a, b));

    private static bool MatchesItem(object stored, object matchValue)
    {
        var method = typeof(NumberRangeReleaseLock).GetMethod("MatchesItem",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        return (bool)method.Invoke(null, [stored, matchValue])!;
    }
}
