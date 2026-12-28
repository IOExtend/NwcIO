using System.Text;
using System.Xml;
using NwcIO.Model.Clash;
using NwcIO.Model.Sets;
using Xunit;

namespace NwcIO.Tests;

// The temporary directory is process-wide. No other test can run while it is overridden.
[CollectionDefinition("Clash XML temporary directory", DisableParallelization = true)]
public sealed class ClashXmlTemporaryDirectoryScope;

[Collection("Clash XML temporary directory")]
public sealed class ClashXmlTemporaryDirectoryTests
{
    [Theory]
    [InlineData("Write", false)]
    [InlineData("WriteDocument", false)]
    [InlineData("Save", false)]
    [InlineData("Write", true)]
    [InlineData("WriteDocument", true)]
    [InlineData("Save", true)]
    public void LargeReportWithNoSystemTempDirectory(string method, bool refuseLaterTest)
    {
        string directory = Path.Combine(Path.GetTempPath(), $"nwcio-clash-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        string missing = Path.Combine(directory, "missing");
        string path = Path.Combine(directory, "clashes.xml");
        string[] variables = ["TMPDIR", "TMP", "TEMP"];
        var oldValues = variables.Select(Environment.GetEnvironmentVariable).ToArray();
        try
        {
            foreach (string variable in variables) Environment.SetEnvironmentVariable(variable, missing);
            Assert.Equal(missing, Path.TrimEndingDirectorySeparator(Path.GetTempPath()));
            Assert.False(Directory.Exists(missing));

            var large = new NwcClashTest("Large");
            for (int i = 0; i < 500; i++)
            {
                large.Results.Add(new NwcClashResult { Name = $"Result {i}", Description = new string('d', 200) });
            }

            using var stream = new MemoryStream();
            if (refuseLaterTest)
            {
                if (method == "Save") File.WriteAllText(path, "original");
                Assert.Throws<NotSupportedException>(Write);
                Assert.Equal(0, stream.Length);
                if (method == "Save") Assert.Equal("original", File.ReadAllText(path));
            }
            else
            {
                Write();
                stream.Position = 0;
                var loaded = Assert.Single(method == "Save" ? NwcXmlClashSerializer.Open(path) : NwcXmlClashSerializer.Read(stream));
                Assert.Equal(large.Results.Select(r => (r.ResultGuid, r.Description)),
                    loaded.Results.Select(r => (r.ResultGuid, r.Description)));
            }
            Assert.Equal(method == "Save" ? new[] { path } : [], Directory.GetFileSystemEntries(directory));

            void Write()
            {
                var tests = Tests();
                if (method == "Save") NwcXmlClashSerializer.Save(path, tests);
                else if (method == "Write") NwcXmlClashSerializer.Write(stream, tests);
                else
                {
                    using var xml = XmlWriter.Create(stream, new XmlWriterSettings { Encoding = new UTF8Encoding(false) });
                    NwcXmlClashSerializer.WriteDocument(xml, tests);
                }
            }

            IEnumerable<NwcClashTest> Tests()
            {
                yield return large;
                if (refuseLaterTest)
                {
                    var condition = new NwcSearchCondition("Item", "Name", NwcSearchOperator.Equals, "Wall")
                    {
                        UnrecognizedTest = "FutureTest",
                    };
                    yield return new NwcClashTest("Unsupported")
                    {
                        SelectionA = NwcClashSelection.FromCondition("Unsupported", condition),
                    };
                }
            }
        }
        finally
        {
            for (int i = 0; i < variables.Length; i++) Environment.SetEnvironmentVariable(variables[i], oldValues[i]);
            Directory.Delete(directory, recursive: true);
        }
    }
}
