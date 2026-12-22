using System.Text;
using NwcIO.Model;
using Xunit;

namespace NwcIO.Tests;

/// <summary>
/// Captures marker presence and UTF-8 byte length without retaining the exported text.
/// Even a single STEP record can be very large, so scan blocks rather than lines.
/// </summary>
internal sealed class TextExportProbe(long byteCount, HashSet<string> found)
{
    internal const int BlockSize = 8192;

    public long ByteCount { get; } = byteCount;

    public bool Contains(string marker) => found.Contains(marker);

    public static TextExportProbe Capture(Action<TextWriter> export, IReadOnlyCollection<string> markers)
    {
        var directory = Directory.CreateTempSubdirectory("nwcio-export-probe-");
        try
        {
            string path = Path.Combine(directory.FullName, "export.txt");
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false), BlockSize, leaveOpen: true))
            {
                export(writer);
            }

            long length = stream.Length;
            stream.Position = 0;
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, BlockSize, leaveOpen: true);
            var remaining = new HashSet<string>(markers, StringComparer.Ordinal);
            var found = new HashSet<string>(StringComparer.Ordinal);
            int overlap = Math.Max(0, remaining.Select(marker => marker.Length).DefaultIfEmpty().Max() - 1);
            char[] buffer = new char[BlockSize + overlap];
            int carried = 0;
            while (remaining.Count > 0)
            {
                int read = reader.ReadBlock(buffer, carried, BlockSize);
                if (read == 0)
                {
                    break;
                }

                int total = carried + read;
                ReadOnlySpan<char> block = buffer.AsSpan(0, total);
                foreach (string marker in markers)
                {
                    if (remaining.Contains(marker)
                        && block.Contains(marker.AsSpan(), StringComparison.Ordinal))
                    {
                        remaining.Remove(marker);
                        found.Add(marker);
                    }
                }

                carried = Math.Min(total, overlap);
                buffer.AsSpan(total - carried, carried).CopyTo(buffer);
            }

            return new TextExportProbe(length, found);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}

public class TextExportProbeTests
{
    [Fact]
    public void Capture_FindsOrdinalMarkersAcrossBlocks_InLongUnicodeLine()
    {
        const string marker = "IFCPROJECT(Стена 😀)";
        string text = new string('x', TextExportProbe.BlockSize - 3) + marker
            + new string('y', TextExportProbe.BlockSize * 4) + "END-ISO-10303-21;";
        string[] markers = [marker, "END-ISO-10303-21;", "ifcproject(", "missing", "yyyyIFC"];
        var probe = TextExportProbe.Capture(writer => writer.Write(text), markers);
        foreach (string candidate in markers)
        {
            Assert.Equal(text.Contains(candidate, StringComparison.Ordinal), probe.Contains(candidate));
        }

        Assert.Equal(Encoding.UTF8.GetByteCount(text), probe.ByteCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Capture_MatchesStringWriterForSyntheticExports(bool ifc4)
    {
        var mesh = new NwcMesh
        {
            Id = 1,
            Name = "Стена 😀",
            Vertices = [new(0, 0, 0), new(1, 0, 0), new(0, 1, 0)],
            Indices = [0, 1, 2],
        };
        var doc = NwcDocument.Create(meshes: [mesh]);
        string[] objMarkers = ["# Wavefront OBJ", "\nv ", "\nf ", $"\no {mesh.Name}{Environment.NewLine}", "missing"];
        var obj = Compare(w => doc.SaveObj(w), objMarkers);
        Assert.True(obj.Contains("\nv "), "OBJ vertex missing");
        Assert.True(obj.Contains("\nf "), "OBJ face missing");
        Assert.True(obj.Contains($"\no {mesh.Name}{Environment.NewLine}"), "named mesh missing from OBJ");
        string[] ifcMarkers = ["ISO-10303-21;", "FILE_SCHEMA(('IFC2X3'));", "FILE_SCHEMA(('IFC4'));",
            "IFCPROJECT(", "DesignTransferView", "IFCCARTESIANPOINTLIST3D(", "IFCTRIANGULATEDFACESET(", "END-ISO-10303-21;"];
        Compare(w => doc.SaveIfc(w, new NwcIfcExportOptions
        {
            SchemaVersion = ifc4 ? NwcIfcSchemaVersion.Ifc4 : NwcIfcSchemaVersion.Ifc2x3,
            ExportTypeObjects = true,
            UseTessellationInIfc4 = true,
        }), ifcMarkers);
    }

    private static TextExportProbe Compare(Action<TextWriter> export, string[] markers)
    {
        using var writer = new StringWriter();
        export(writer);
        string text = writer.ToString();
        var probe = TextExportProbe.Capture(export, markers);
        foreach (string marker in markers)
        {
            Assert.Equal(text.Contains(marker, StringComparison.Ordinal), probe.Contains(marker));
        }

        Assert.Equal(Encoding.UTF8.GetByteCount(text), probe.ByteCount);
        return probe;
    }
}
