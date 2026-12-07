using Xunit;

namespace NwcIO.Tests;

public class PartitionLengthUnitTests
{
    [Theory]
    [InlineData(0, NwcLengthUnit.Meters)]
    [InlineData(2, NwcLengthUnit.Millimeters)]
    [InlineData(3, NwcLengthUnit.Feet)]
    [InlineData(97, NwcLengthUnit.Unknown)]
    public void Open_RootPartition_UsesDeclaredLinearUnit(int code, NwcLengthUnit unit)
    {
        using var input = File(Partition(code));
        Assert.Equal(unit, NwcDocument.Open(input).LengthUnit);
    }

    [Theory]
    [InlineData("LcNwcLoaderPlugin:lclddwg", 2, NwcLengthUnit.Millimeters)]
    [InlineData("LcNwcLoaderPlugin:lcldrvm", 0, NwcLengthUnit.Meters)]
    [InlineData("LcNwcLoaderPlugin:lclddwg-alias", 2, NwcLengthUnit.Unknown)]
    public void Open_LegacyPartition_UsesOnlyTheKnownLoaderIdentifier(string loader, int code, NwcLengthUnit unit)
    {
        using var input = File(Partition(code, loader));
        Assert.Equal(unit, NwcDocument.Open(input).LengthUnit);
    }

    [Fact]
    public void Open_ExplicitUnit_OverridesThePartition()
    {
        using var input = File(Partition(2));
        var doc = NwcDocument.Open(input, new NwcReaderOptions { LengthUnit = NwcLengthUnit.Feet });
        Assert.Equal(0.3048, doc.MetresPerUnit);
    }

    [Fact]
    public void Open_TruncatedRootPartition_DoesNotAssumeMetres()
    {
        using var input = File(Partition(0)[..^16]);
        Assert.Equal(NwcLengthUnit.Unknown, NwcDocument.Open(input).LengthUnit);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public void Open_IncompleteRootFraming_IgnoresACompleteUnitSuffix(bool includeNode, bool includeTrailer)
    {
        using var input = File(Partition(2, includeNode: includeNode, includeTrailer: includeTrailer));
        Assert.Equal(NwcLengthUnit.Unknown, NwcDocument.Open(input).LengthUnit);
    }

    private static MemoryStream File(byte[] partition) => new(SyntheticNwcFile.Build(FormatVectors.H1, null, [], [],
        extraStreams: [("cache\\LcOpNwdPartition", partition)]));

    private static byte[] Partition(int unit, string loader = "lcodpdbx0", bool includeNode = true, bool includeTrailer = true)
    {
        var w = new LcGraphWriter();
        w.New(32);
        w.Str("").Str("Root");
        if (includeNode)
        {
            HierarchyParserTests.Username(w, "File", "LcOaPartition");
            w.Int(0).Int(0).Int(0);
        }
        if (includeTrailer)
        {
            w.Int(2).Int(0).Double(0).Double(0).Double(0).Int(0);
        }
        w.Str(loader).Int(431).Int(unit).Int(1);
        for (int i = 0; i < 6; i++) w.Double(0);
        w.Int(0).Str("").Int(1).Str("input.dwg");
        for (int i = 0; i < 7; i++) w.Double(0);
        return w.Int(0).Int(0).ToArray();
    }
}
