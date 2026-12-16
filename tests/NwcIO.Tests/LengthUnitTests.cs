using Xunit;
using NwcIO.Internal.Container;
using NwcIO.Model;

namespace NwcIO.Tests;

public class LengthUnitTests
{
    [Theory]
    [InlineData("LcNwcLoaderPlugin:lcldrevit", NwcLengthUnit.Feet, 0.3048, true)]
    [InlineData("LcNwcLoaderPlugin:mock", NwcLengthUnit.Unknown, null, false)]
    [InlineData("nwexportrevit", NwcLengthUnit.Feet, 0.3048, true)]
    [InlineData("NWEXPORTREVIT", NwcLengthUnit.Unknown, null, false)]
    [InlineData("nwexportrevit2", NwcLengthUnit.Unknown, null, false)]
    public void Open_LoaderPlugin_DecidesTheUnit(string plugin, NwcLengthUnit unit, double? metres, bool revit)
    {
        var doc = NwcDocument.Open(new MemoryStream(NwcContainerWriter.Write([SyntheticNwcFile.PartitionHeader("a.rvt", 1, plugin)])));
        Assert.Equal(unit, doc.LengthUnit);
        Assert.Equal(metres, doc.MetresPerUnit);
        Assert.Equal(revit, doc.IsRevitSource);
    }

    [Theory]
    [InlineData(NwcLengthUnit.Feet)]
    [InlineData(NwcLengthUnit.Meters)]
    [InlineData(NwcLengthUnit.Centimeters)]
    [InlineData(NwcLengthUnit.Millimeters)]
    [InlineData(NwcLengthUnit.Inches)]
    [InlineData(NwcLengthUnit.Yards)]
    [InlineData(NwcLengthUnit.Kilometers)]
    [InlineData(NwcLengthUnit.Miles)]
    [InlineData(NwcLengthUnit.Micrometers)]
    [InlineData(NwcLengthUnit.Mils)]
    [InlineData(NwcLengthUnit.Microinches)]
    public void Save_PreservesKnownUnitsWithoutChangingExportOptions(NwcLengthUnit unit)
    {
        var info = new NwcFileInfo { LengthUnit = unit, Options = ["Detail", "High"] };
        var original = NwcDocument.Create(info);
        var reopened = NwcDocument.Open(new MemoryStream(original.ToByteArray()));
        Assert.Equal(unit, reopened.LengthUnit);
        Assert.Equal(["Detail", "High"], info.Options);
        Assert.Equal(info.Options, reopened.FileInfo.Options);
    }

    [Fact]
    public async Task SaveAsync_PreservesOverriddenUnitsAcrossRepeatedSaves()
    {
        var source = NwcDocument.Create(new NwcFileInfo { LoaderPlugin = "nwexportrevit" });
        var millimetres = NwcDocument.Open(new MemoryStream(source.ToByteArray()),
            new NwcReaderOptions { LengthUnit = NwcLengthUnit.Millimeters });
        using var output = new MemoryStream();
        await millimetres.SaveAsync(output);
        output.Position = 0;
        var reopened = await NwcDocument.OpenAsync(output);
        Assert.Equal(0.001, reopened.MetresPerUnit);
        Assert.True(reopened.IsRevitSource);
        Assert.Empty(reopened.FileInfo.Options);

        output.Position = 0;
        var feet = NwcDocument.Open(output, new NwcReaderOptions { LengthUnit = NwcLengthUnit.Feet });
        var savedAgain = NwcDocument.Open(new MemoryStream(feet.ToByteArray()));
        Assert.Equal(NwcLengthUnit.Feet, savedAgain.LengthUnit);
        Assert.Empty(savedAgain.FileInfo.Options);
    }

    [Theory]
    [InlineData("99")]
    [InlineData("1")]
    [InlineData("Feet,Meters")]
    [InlineData("Meters ")]
    public void Open_UnrecognizedWriterUnit_DoesNotChangeLoaderInference(string value)
    {
        string option = "IOExtend.NwcWriter.LengthUnit/1:" + value;
        var header = new LcGraphWriter().Long(7).Str("File.rvt").Int(-1).Long(0).Long(0)
            .Str("nwexportrevit").Str(option).ToArray();
        using var file = new MemoryStream(NwcContainerWriter.Write([header]));
        var reopened = NwcDocument.Open(file);
        Assert.Equal(NwcLengthUnit.Feet, reopened.LengthUnit);
        Assert.Equal([option], reopened.FileInfo.Options);
    }

    [Fact]
    public void Create_FollowsTheFileInfo()
    {
        Assert.Equal(NwcLengthUnit.Unknown, NwcDocument.Create().LengthUnit);   // default loader LcOpRevitExport
        Assert.Equal(NwcLengthUnit.Feet, NwcDocument.Create(new NwcFileInfo { LoaderPlugin = "LcNwcLoaderPlugin:lcldrevit" }).LengthUnit);
    }
}
