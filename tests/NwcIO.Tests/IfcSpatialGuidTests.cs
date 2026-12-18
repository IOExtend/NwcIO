using System.Text.RegularExpressions;
using NwcIO.Model;
using Xunit;

namespace NwcIO.Tests;

public sealed class IfcSpatialGuidTests
{
    [Theory]
    [InlineData(false, NwcIfcSchemaVersion.Ifc4, 8)]
    [InlineData(true, NwcIfcSchemaVersion.Ifc4, 10)]
    [InlineData(false, NwcIfcSchemaVersion.Ifc2x3, 8)]
    [InlineData(true, NwcIfcSchemaVersion.Ifc2x3, 10)]
    public void SaveIfc_SpatialAndTypeGlobalIdsAreSourceSpecificAndRepeatable(
        bool assembly, NwcIfcSchemaVersion schema, int expectedSpatialCount)
    {
        static NwcDocument Model(string sourcePath) => NwcDocument.Create(
            fileInfo: new NwcFileInfo { SourcePath = sourcePath },
            meshes:
            [
                new NwcMesh
                {
                    Id = 1,
                    Name = "Basic Wall",
                    Vertices = [new(0, 0, 0), new(1, 0, 0), new(0, 1, 0)],
                    Indices = [0, 1, 2],
                },
            ]);

        string Export(string sourcePath)
        {
            var options = new NwcIfcExportOptions { SchemaVersion = schema, ExportTypeObjects = true };
            if (!assembly)
            {
                return Model(sourcePath).ToIfcString(options);
            }

            using var writer = new StringWriter();
            NwcAssembly.Create("Assembly", Model("common.nwd"), Model(sourcePath)).SaveIfc(writer, options);
            return writer.ToString();
        }

        string[] ExportIds(string sourcePath)
        {
            string ifc = Export(sourcePath);
            var spatial = Regex.Matches(ifc,
                @"=IFC(?:PROJECT|SITE|BUILDING|BUILDINGSTOREY|RELAGGREGATES|RELCONTAINEDINSPATIALSTRUCTURE)\('([^']+)'");
            Assert.Equal(expectedSpatialCount, spatial.Count);

            // Both walls of an assembly share one type and one assignment within the file.
            var type = Assert.Single(Regex.Matches(ifc, @"=IFCWALLTYPE\('([^']+)'"));
            var assignment = Assert.Single(Regex.Matches(ifc, @"=IFCRELDEFINESBYTYPE\('([^']+)'"));
            return [.. spatial.Select(match => match.Groups[1].Value), type.Groups[1].Value, assignment.Groups[1].Value];
        }

        var first = ExportIds("north-wing.nwd");
        var second = ExportIds("south-wing.nwd");

        Assert.Equal(first, ExportIds("north-wing.nwd"));
        Assert.Distinct(first);
        Assert.Empty(first.Intersect(second));
    }
}
