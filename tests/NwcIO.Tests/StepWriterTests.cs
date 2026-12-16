using NwcIO.Internal.Export;
using Xunit;

namespace NwcIO.Tests;

public class StepWriterTests
{
    [Theory]
    // U+1F3D7 BUILDING CONSTRUCTION and U+20B9F, outside the Basic Multilingual Plane.
    [InlineData("A\U0001F3D7", @"A\X4\0001F3D7\X0\")]
    [InlineData("\U0001F3D7\U00020B9F", @"\X4\0001F3D700020B9F\X0\")]
    [InlineData("Т\U0001F3D7Т", @"\X2\0422\X0\\X4\0001F3D7\X0\\X2\0422\X0\")]
    [InlineData("\U0001F3D7\u00E9", @"\X4\0001F3D7\X0\\X\E9")]
    public void StepWriter_EscapesCharactersOutsideTheBmpAsFourByteCodes(string text, string expected) =>
        Assert.Equal(expected, StepWriter.Escape(text));

    [Fact]
    public void StepWriter_KeepsUnpairedSurrogatesAsTwoByteCodes() =>
        Assert.Equal(@"\X2\D83C\X0\a\X2\DFD7\X0\", StepWriter.Escape("\uD83Ca\uDFD7"));

    [Fact]
    public void StepWriter_StreamsHeaderAndEntitiesBeforeCompletion()
    {
        using var output = new StringWriter();

        var writer = new StepWriter(output, "streamed.ifc");

        Assert.Contains("ISO-10303-21;", output.ToString());
        Assert.Contains("FILE_SCHEMA(('IFC2X3'));", output.ToString());
        Assert.DoesNotContain("END-ISO-10303-21;", output.ToString());
        Assert.Equal(1, CountOf(output.ToString(), "ENDSEC;")); // header section only

        int first = writer.Add("IFCCARTESIANPOINT", "0.,0.,0.");
        int second = writer.Add("IFCDIRECTION", "(0.,0.,1.)");

        string written = output.ToString();
        Assert.Contains($"#{first}=IFCCARTESIANPOINT(0.,0.,0.);", written);
        Assert.Contains($"#{second}=IFCDIRECTION((0.,0.,1.));", written);

        writer.Complete();
        Assert.Equal(2, CountOf(output.ToString(), "ENDSEC;")); // header and data sections
        Assert.Contains("END-ISO-10303-21;", output.ToString());
    }

    private static int CountOf(string text, string value)
    {
        int count = 0;
        for (int i = text.IndexOf(value, StringComparison.Ordinal); i >= 0; i = text.IndexOf(value, i + 1, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }
}
