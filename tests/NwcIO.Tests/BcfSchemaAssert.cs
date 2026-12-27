using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;
using System.Xml.Schema;
using Xunit;

namespace NwcIO.Tests;

internal static class BcfSchemaAssert
{
    internal static void ValidArchive(ZipArchive archive, int topicCount)
    {
        var errors = new List<string>();
        foreach (var (entryName, schemaName) in new[] { ("markup.bcf", "markup.xsd"), ("viewpoint.bcfv", "visinfo.xsd"), ("bcf.version", "version.xsd") })
        {
            using var schemaStream = typeof(BcfSchemaAssert).Assembly.GetManifestResourceStream($"NwcIO.Tests.Schemas.Bcf21.{schemaName}");
            Assert.NotNull(schemaStream);
            using var schemaReader = XmlReader.Create(schemaStream);
            var schemas = new XmlSchemaSet();
            schemas.Add(null, schemaReader);
            schemas.Compile();

            // The version file belongs at the archive root; markup and viewpoints in the topic folders
            var entries = entryName == "bcf.version"
                ? archive.Entries.Where(e => e.FullName == entryName).ToList()
                : archive.Entries.Where(e => e.Name == entryName && e.FullName != entryName).ToList();
            Assert.Equal(entryName == "bcf.version" ? 1 : topicCount, entries.Count);
            foreach (var entry in entries)
            {
                var settings = new XmlReaderSettings
                {
                    ValidationType = ValidationType.Schema,
                    Schemas = schemas,
                    ValidationFlags = XmlSchemaValidationFlags.ReportValidationWarnings,
                };
                settings.ValidationEventHandler += (_, e) => errors.Add($"{entry.FullName}: {e.Message}");
                using var stream = entry.Open();
                using var reader = XmlReader.Create(stream, settings);
                while (reader.Read())
                {
                }
            }
        }

        Assert.True(errors.Count == 0, string.Join(Environment.NewLine, errors));

        // version.xsd accepts an empty Version, so check the values too
        using var versionStream = archive.GetEntry("bcf.version")!.Open();
        var version = XDocument.Load(versionStream).Root!;
        Assert.Equal("Version", version.Name.LocalName);
        Assert.Equal("2.1", (string?)version.Attribute("VersionId"));
        Assert.Equal("2.1", Assert.Single(version.Elements(), e => e.Name.LocalName == "DetailedVersion").Value);
    }
}
