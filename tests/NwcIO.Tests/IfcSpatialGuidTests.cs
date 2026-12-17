using System.Text.RegularExpressions;
using NwcIO.Model;
using Xunit;

namespace NwcIO.Tests;

public sealed class IfcSpatialGuidTests
{
    [Theory]
    [InlineData(false, 8)]
    [InlineData(true, 10)]
    public void SaveIfc_SpatialGlobalIdsAreSourceSpecificAndRepeatable(bool assembly, int expectedCount)
    {
        static NwcDocument Model(string sourcePath) => NwcDocument.Create(
            fileInfo: new NwcFileInfo { SourcePath = sourcePath },
            meshes:
            [
                new NwcMesh
                {
                    Id = 1,
                    Vertices = [new(0, 0, 0), new(1, 0, 0), new(0, 1, 0)],
                    Indices = [0, 1, 2],
                },
            ]);

        string Export(string sourcePath)
        {
            var options = new NwcIfcExportOptions { SchemaVersion = NwcIfcSchemaVersion.Ifc4 };
            if (!assembly)
            {
                return Model(sourcePath).ToIfcString(options);
            }

            using var writer = new StringWriter();
            NwcAssembly.Create("Assembly", Model("common.nwd"), Model(sourcePath)).SaveIfc(writer, options);
            return writer.ToString();
        }

        static string[] SpatialIds(string ifc) => Regex.Matches(ifc,
                @"=IFC(?:PROJECT|SITE|BUILDING|BUILDINGSTOREY|RELAGGREGATES|RELCONTAINEDINSPATIALSTRUCTURE)\('([^']+)'")
            .Select(match => match.Groups[1].Value)
            .ToArray();

        var first = SpatialIds(Export("north-wing.nwd"));
        var second = SpatialIds(Export("south-wing.nwd"));
        var repeated = SpatialIds(Export("north-wing.nwd"));

        Assert.Equal(first, repeated);
        Assert.Equal(expectedCount, first.Length);
        Assert.Equal(expectedCount, second.Length);
        Assert.Distinct(first);
        Assert.Empty(first.Intersect(second));
    }
}
