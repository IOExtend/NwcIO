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
    [InlineData("LcNwcLoaderPlugin:lcldskp", 1, NwcLengthUnit.Centimeters)]
    [InlineData("nwexportdbx", 2, NwcLengthUnit.Millimeters)]
    [InlineData("nwexportrevit", 0, NwcLengthUnit.Meters)]
    [InlineData("LcNwcLoaderPlugin:lcldskp2", 1, NwcLengthUnit.Unknown)]
    [InlineData("nwexportdbx2", 2, NwcLengthUnit.Unknown)]
    [InlineData("nwexportrevit2", 3, NwcLengthUnit.Unknown)]
    [InlineData("LcNwcLoaderPlugin:lcldvue", 3, NwcLengthUnit.Feet)]
    [InlineData("LcNwcLoaderPlugin:lcldrevit", 3, NwcLengthUnit.Feet)]
    [InlineData("LcNwcLoaderPlugin:lcldrevit", 2, NwcLengthUnit.Millimeters)]
    [InlineData("LcNwcLoaderPlugin:lcldrevit-alias", 3, NwcLengthUnit.Unknown)]
    [InlineData("LcNwcLoaderPlugin:lcldvue-alias", 3, NwcLengthUnit.Unknown)]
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

    [Theory]
    [InlineData(0, false, NwcLengthUnit.Unknown)]
    [InlineData(12, false, NwcLengthUnit.Unknown)]
    [InlineData(13, false, NwcLengthUnit.Millimeters)]
    [InlineData(11, true, NwcLengthUnit.Unknown)]
    [InlineData(12, true, NwcLengthUnit.Millimeters)]
    public void Open_RootPartition_RequiresACompleteLight(int lightDoubles, bool hasAsset, NwcLengthUnit unit)
    {
        using var input = File(Partition(2, lightDoubles: lightDoubles, hasAsset: hasAsset));
        Assert.Equal(unit, NwcDocument.Open(input).LengthUnit);
    }

    [Theory]
    [InlineData(12, false, 13, NwcLengthUnit.Meters)]
    [InlineData(12, true, 13, NwcLengthUnit.Meters)]
    [InlineData(13, false, 13, NwcLengthUnit.Meters)]
    [InlineData(11, false, 13, NwcLengthUnit.Unknown)]
    [InlineData(12, false, 12, NwcLengthUnit.Unknown)]
    public void Open_RootPartition_ValidatesBothLightsAcrossAShortFirstLight(
        int firstDoubles, bool hasAsset, int secondDoubles, NwcLengthUnit expected)
    {
        using var input = File(Partition(0, lightDoubles: firstDoubles, hasAsset: hasAsset, secondLightDoubles: secondDoubles));
        Assert.Equal(expected, NwcDocument.Open(input).LengthUnit);
    }

    [Theory]
    [InlineData(0, NwcLengthUnit.Meters)]
    [InlineData(1, NwcLengthUnit.Unknown)]
    public void Open_VuePartition_ValidatesType16LightProperty(int value, NwcLengthUnit expected)
    {
        using var input = File(Partition(0, "LcNwcLoaderPlugin:lcldvue", lightDoubles: 12, hasAsset: true, type16Value: value));
        Assert.Equal(expected, NwcDocument.Open(input).LengthUnit);
    }

    [Fact]
    public void Open_RootPartition_WithLegacyLightSelector_UsesDeclaredUnit()
    {
        using var input = File(Partition(2, lightDoubles: 13, lightSelector: -1));
        Assert.Equal(NwcLengthUnit.Millimeters, NwcDocument.Open(input).LengthUnit);
    }

    private static MemoryStream File(byte[] partition) => new(SyntheticNwcFile.Build(FormatVectors.H1, null, [], [],
        extraStreams: [("cache\\LcOpNwdPartition", partition)]));

    private static byte[] Partition(int unit, string loader = "lcodpdbx0", bool includeNode = true,
        bool includeTrailer = true, int? lightDoubles = null, bool hasAsset = false, int? type16Value = null, int lightSelector = 0,
        int? secondLightDoubles = null)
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
            w.Int(2).Int(lightDoubles is null ? 0 : secondLightDoubles is null ? 1 : 2);
            if (lightDoubles is int count)
            {
                w.New(27);
                w.Int(1);
                if (hasAsset)
                {
                    w.New(182);
                    w.Str("Library").Str("Light").Int(type16Value.HasValue ? 2 : 1);
                    if (type16Value is int value)
                    {
                        w.Int(16).Int(0).Str("reference").Int(1).Int(1).Int(0).Int(value);
                    }
                    w.Int(9).Int(0).Str("axis").Int(3).Int(1).Int(0).Double(0).Double(1).Double(0);
                    w.Null().Int(0).Int(0).Int(0).Int(0); // schema and GUID
                    w.Int(0).Int(0).Int(0).Str("").Str("").Str("");
                }
                else if (count > 0)
                {
                    w.Int(lightSelector);
                }
                for (int i = 0; i < count; i++) w.Double(0);
            }
            if (secondLightDoubles is int secondCount)
            {
                w.New(27);
                w.Int(1).Int(0);
                for (int i = 0; i < secondCount; i++) w.Double(0);
            }
            w.Double(0).Double(0).Double(0).Int(0);
        }
        w.Str(loader).Int(431).Int(unit).Int(1);
        for (int i = 0; i < 6; i++) w.Double(0);
        w.Int(0).Str("").Int(1).Str("input.dwg");
        for (int i = 0; i < 7; i++) w.Double(0);
        return w.Int(0).Int(0).ToArray();
    }
}
