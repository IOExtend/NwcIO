using NwcIO.Model;
using Xunit;

namespace NwcIO.Tests;

public sealed class IfcNonFiniteTransformTests
{
    [Theory]
    [InlineData(NwcIfcSchemaVersion.Ifc4)]
    [InlineData(NwcIfcSchemaVersion.Ifc2x3)]
    public void SaveIfc_NonFiniteTransform_DoesNotSubstituteLocalVertices(NwcIfcSchemaVersion schema)
    {
        var mesh = new NwcMesh
        {
            Id = 17,
            Vertices = [new(0, 0, 0), new(1, 0, 0), new(0, 1, 0)],
            Indices = [0, 1, 2],
            Transform = new NwcTransform
            {
                Id = 3,
                Matrix = [double.NaN, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1],
            },
        };

        var document = NwcDocument.Create(meshes: [mesh]);

        var options = new NwcIfcExportOptions { SchemaVersion = schema, WorldCoordinates = true };
        Assert.Throws<InvalidDataException>(() => document.ToIfcString(options));

        using var writer = new StringWriter();
        var assembly = NwcAssembly.Create("Assembly", document);
        Assert.Throws<InvalidDataException>(() => assembly.SaveIfc(writer, options));

        string local = document.ToIfcString(new NwcIfcExportOptions { SchemaVersion = schema, WorldCoordinates = false });
        Assert.Contains("IFCSHAPEREPRESENTATION(", local);
    }
}
