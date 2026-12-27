using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace NwcIO.Model.Clash;

/// <summary>
/// Exports Navisworks Clash Detective results to buildingSMART BIM Collaboration Format (BCF 2.1)
/// zip archives (.bcfzip) for direct issue coordination in Revit, Solibri, Archicad, and BIMcollab.
/// </summary>
public static class NwcClashBcfExporter
{
    private static readonly XmlWriterSettings Settings = new()
    {
        Indent = true,
        Encoding = new UTF8Encoding(false),
        OmitXmlDeclaration = false,
    };

    /// <summary>
    /// Saves a collection of clash results as a BCF 2.1 (.bcfzip) file to disk.
    /// </summary>
    public static void Save(string path, IEnumerable<NwcClashResult> clashes, string projectName = "Navisworks Clash Coordination")
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(clashes);

        string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }

        using var fs = File.Create(path);
        Write(fs, clashes, projectName);
    }

    /// <summary>
    /// Exports a clash test, including both standalone results and grouped clashes, to a BCF 2.1 archive file.
    /// </summary>
    public static void Save(string path, NwcClashTest test, string? projectName = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(test);

        string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }

        using var fs = File.Create(path);
        Write(fs, test, projectName ?? test.Name);
    }

    /// <summary>
    /// Writes a clash test, including both standalone results and grouped clashes, to a BCF 2.1 zip stream.
    /// </summary>
    public static void Write(Stream stream, NwcClashTest test, string projectName = "Navisworks Clash Coordination")
    {
        ArgumentNullException.ThrowIfNull(test);
        WriteTests(stream, [test], projectName);
    }

    /// <summary>
    /// Saves clash tests, including both standalone results and grouped clashes, to one BCF 2.1 archive file.
    /// </summary>
    internal static void SaveTests(
        string path, IEnumerable<NwcClashTest> tests, string projectName = "Navisworks Clash Coordination",
        NwcLengthUnit lengthUnit = NwcLengthUnit.Unknown)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(tests);

        string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }

        using var fs = File.Create(path);
        WriteTests(fs, tests, projectName, lengthUnit);
    }

    /// <summary>
    /// Writes clash tests, including both standalone results and grouped clashes, to one BCF 2.1 zip stream:
    /// a topic per clash group and a topic per clash that is in no group.
    /// </summary>
    internal static void WriteTests(
        Stream stream, IEnumerable<NwcClashTest> tests, string projectName = "Navisworks Clash Coordination",
        NwcLengthUnit lengthUnit = NwcLengthUnit.Unknown)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(tests);

        using var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true);

        // 1. Root bcf.version
        WriteBcfVersion(archive);

        foreach (var test in tests)
        {
            WriteTest(archive, test, projectName, lengthUnit);
        }
    }

    private static void WriteTest(ZipArchive archive, NwcClashTest test, string projectName, NwcLengthUnit lengthUnit)
    {
        // Export Clash Groups as unified topics
        foreach (var group in test.Groups)
        {
            string topicFolder = group.GroupGuid.ToString("D");

            var markupEntry = archive.CreateEntry($"{topicFolder}/markup.bcf", CompressionLevel.Optimal);
            using (var s = markupEntry.Open())
            using (var xml = XmlWriter.Create(s, Settings))
            {
                WriteGroupMarkupXml(xml, group, projectName);
            }

            var vpEntry = archive.CreateEntry($"{topicFolder}/viewpoint.bcfv", CompressionLevel.Optimal);
            using (var s = vpEntry.Open())
            using (var xml = XmlWriter.Create(s, Settings))
            {
                WriteGroupViewpointXml(xml, group, lengthUnit);
            }
        }

        // Export standalone clash results
        foreach (var clash in test.Results)
        {
            string topicFolder = clash.ResultGuid.ToString("D");

            var markupEntry = archive.CreateEntry($"{topicFolder}/markup.bcf", CompressionLevel.Optimal);
            using (var s = markupEntry.Open())
            using (var xml = XmlWriter.Create(s, Settings))
            {
                WriteMarkupXml(xml, clash, projectName);
            }

            var vpEntry = archive.CreateEntry($"{topicFolder}/viewpoint.bcfv", CompressionLevel.Optimal);
            using (var s = vpEntry.Open())
            using (var xml = XmlWriter.Create(s, Settings))
            {
                WriteViewpointXml(xml, clash, lengthUnit);
            }
        }
    }

    private static void WriteBcfVersion(ZipArchive archive)
    {
        var versionEntry = archive.CreateEntry("bcf.version", CompressionLevel.Optimal);
        using var writer = new StreamWriter(versionEntry.Open(), new UTF8Encoding(false));
        writer.WriteLine("""<?xml version="1.0" encoding="UTF-8"?>""");
        writer.WriteLine("""<Version VersionId="2.1"><DetailedVersion>2.1</DetailedVersion></Version>""");
    }

    /// <summary>
    /// Writes clash results into a stream as a BCF 2.1 zip archive.
    /// </summary>
    public static void Write(Stream stream, IEnumerable<NwcClashResult> clashes, string projectName = "Navisworks Clash Coordination")
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(clashes);

        using var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true);

        // 1. Root bcf.version
        WriteBcfVersion(archive);

        // 2. Per-clash topic folders
        foreach (var clash in clashes)
        {
            string topicFolder = clash.ResultGuid.ToString("D");

            // Write markup.bcf
            var markupEntry = archive.CreateEntry($"{topicFolder}/markup.bcf", CompressionLevel.Optimal);
            using (var s = markupEntry.Open())
            using (var xml = XmlWriter.Create(s, Settings))
            {
                WriteMarkupXml(xml, clash, projectName);
            }

            // Write viewpoint.bcfv
            var vpEntry = archive.CreateEntry($"{topicFolder}/viewpoint.bcfv", CompressionLevel.Optimal);
            using (var s = vpEntry.Open())
            using (var xml = XmlWriter.Create(s, Settings))
            {
                WriteViewpointXml(xml, clash);
            }
        }
    }

    private static void WriteMarkupXml(XmlWriter xml, NwcClashResult clash, string projectName)
    {
        xml.WriteStartDocument();
        xml.WriteStartElement("Markup");
        xml.WriteAttributeString("xmlns", "xsi", null, "http://www.w3.org/2001/XMLSchema-instance");

        xml.WriteStartElement("Header");
        xml.WriteStartElement("File");
        xml.WriteElementString("Filename", projectName);
        xml.WriteElementString("Date", clash.CreatedDate.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
        xml.WriteEndElement(); // File
        xml.WriteEndElement(); // Header

        xml.WriteStartElement("Topic");
        xml.WriteAttributeString("Guid", clash.ResultGuid.ToString("D"));
        xml.WriteAttributeString("TopicType", "Clash");
        xml.WriteAttributeString("TopicStatus", clash.Status.ToString());

        string title = string.IsNullOrWhiteSpace(clash.Description)
            ? $"{clash.Name}: {clash.Item1.Name} vs {clash.Item2.Name}"
            : clash.Description;

        xml.WriteElementString("Title", title);
        xml.WriteElementString("Priority", "High");

        var descBuilder = new StringBuilder();
        descBuilder.Append(CultureInfo.InvariantCulture, $"Clash {clash.Name} between {clash.Item1.Name} and {clash.Item2.Name}.");
        if (clash.Distance != 0.0)
        {
            descBuilder.Append(CultureInfo.InvariantCulture, $" Distance: {clash.Distance:F3} document units.");
        }
        if (!string.IsNullOrEmpty(clash.GridLocation))
        {
            descBuilder.Append(CultureInfo.InvariantCulture, $" Location: {clash.GridLocation}.");
        }

        xml.WriteElementString("CreationDate", clash.CreatedDate.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
        xml.WriteElementString("CreationAuthor", "NwcIO Clash Detective");

        if (!string.IsNullOrEmpty(clash.AssignedTo))
        {
            xml.WriteElementString("AssignedTo", clash.AssignedTo);
        }

        xml.WriteElementString("Description", descBuilder.ToString());
        xml.WriteEndElement(); // Topic

        // Comments
        if (clash.Comments.Count > 0)
        {
            foreach (var comment in clash.Comments)
            {
                xml.WriteStartElement("Comment");
                xml.WriteAttributeString("Guid", Guid.NewGuid().ToString("D"));
                xml.WriteElementString("Date", comment.Date.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
                xml.WriteElementString("Author", comment.Author);
                xml.WriteElementString("Comment", comment.Body);
                xml.WriteEndElement(); // Comment
            }
        }

        xml.WriteStartElement("Viewpoints");
        xml.WriteAttributeString("Guid", clash.ResultGuid.ToString("D"));
        xml.WriteElementString("Viewpoint", "viewpoint.bcfv");
        xml.WriteEndElement(); // Viewpoints

        xml.WriteEndElement(); // Markup
        xml.WriteEndDocument();
    }

    private static void WriteViewpointXml(XmlWriter xml, NwcClashResult clash, NwcLengthUnit lengthUnit = NwcLengthUnit.Unknown)
    {
        xml.WriteStartDocument();
        xml.WriteStartElement("VisualizationInfo");
        xml.WriteAttributeString("Guid", clash.ResultGuid.ToString("D"));

        // Components selection
        var guids = new List<string>();
        if (!string.IsNullOrEmpty(clash.Item1.IfcGuid)) guids.Add(clash.Item1.IfcGuid);
        if (!string.IsNullOrEmpty(clash.Item2.IfcGuid)) guids.Add(clash.Item2.IfcGuid);

        if (guids.Count > 0)
        {
            xml.WriteStartElement("Components");
            xml.WriteStartElement("Selection");
            foreach (var guid in guids)
            {
                xml.WriteStartElement("Component");
                xml.WriteAttributeString("IfcGuid", guid);
                xml.WriteEndElement();
            }
            xml.WriteEndElement(); // Selection
            xml.WriteStartElement("Visibility");
            xml.WriteAttributeString("DefaultVisibility", "true");
            xml.WriteEndElement(); // Visibility
            xml.WriteEndElement(); // Components
        }

        // Camera positioning
        xml.WriteStartElement("PerspectiveCamera");

        double scale = clash.LengthUnit.GetMetresPerUnit() ?? lengthUnit.GetMetresPerUnit() ?? 1.0;
        var target = clash.ClashPoint * scale;
        var offset = new Vector3d(5.0, -5.0, 3.5);
        var eye = target + offset;
        var dir = (target - eye).Normalize();

        xml.WriteStartElement("CameraViewPoint");
        xml.WriteElementString("X", eye.X.ToString("0.######", CultureInfo.InvariantCulture));
        xml.WriteElementString("Y", eye.Y.ToString("0.######", CultureInfo.InvariantCulture));
        xml.WriteElementString("Z", eye.Z.ToString("0.######", CultureInfo.InvariantCulture));
        xml.WriteEndElement();

        xml.WriteStartElement("CameraDirection");
        xml.WriteElementString("X", dir.X.ToString("0.######", CultureInfo.InvariantCulture));
        xml.WriteElementString("Y", dir.Y.ToString("0.######", CultureInfo.InvariantCulture));
        xml.WriteElementString("Z", dir.Z.ToString("0.######", CultureInfo.InvariantCulture));
        xml.WriteEndElement();

        xml.WriteStartElement("CameraUpVector");
        xml.WriteElementString("X", "0");
        xml.WriteElementString("Y", "0");
        xml.WriteElementString("Z", "1");
        xml.WriteEndElement();

        xml.WriteElementString("FieldOfView", "60");
        xml.WriteEndElement(); // PerspectiveCamera

        xml.WriteEndElement(); // VisualizationInfo
        xml.WriteEndDocument();
    }

    private static void WriteGroupMarkupXml(XmlWriter xml, NwcClashGroup group, string projectName)
    {
        xml.WriteStartDocument();
        xml.WriteStartElement("Markup");
        xml.WriteAttributeString("xmlns", "xsi", null, "http://www.w3.org/2001/XMLSchema-instance");

        xml.WriteStartElement("Header");
        xml.WriteStartElement("File");
        xml.WriteElementString("Filename", projectName);
        xml.WriteElementString("Date", group.CreatedDate.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
        xml.WriteEndElement(); // File
        xml.WriteEndElement(); // Header

        xml.WriteStartElement("Topic");
        xml.WriteAttributeString("Guid", group.GroupGuid.ToString("D"));
        xml.WriteAttributeString("TopicType", "ClashGroup");
        xml.WriteAttributeString("TopicStatus", group.Status.ToString());

        xml.WriteElementString("Title", $"[Group] {group.Name} ({group.Clashes.Count} items)");
        xml.WriteElementString("CreationDate", group.CreatedDate.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
        xml.WriteElementString("CreationAuthor", "NwcClashGrouper");

        var sb = new StringBuilder();
        if (!string.IsNullOrEmpty(group.Description))
        {
            sb.AppendLine(group.Description);
        }
        sb.AppendLine(CultureInfo.InvariantCulture, $"Clash Group: {group.Name} with {group.Clashes.Count} collisions.");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Worst Penetration: {group.Distance:F4} document units");
        sb.AppendLine("Participating Items:");
        foreach (var c in group.Clashes.Take(20))
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $" - {c.Name}: {c.Item1.Name} vs {c.Item2.Name} (Distance: {c.Distance:F3} document units)");
        }
        if (group.Clashes.Count > 20)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $" ... and {group.Clashes.Count - 20} more.");
        }
        xml.WriteElementString("Description", sb.ToString().TrimEnd());

        xml.WriteEndElement(); // Topic

        // Comments
        var allComments = group.Comments.Concat(group.Clashes.SelectMany(c => c.Comments)).ToList();
        if (allComments.Count > 0)
        {
            foreach (var comment in allComments)
            {
                xml.WriteStartElement("Comment");
                xml.WriteAttributeString("Guid", Guid.NewGuid().ToString("D"));
                xml.WriteElementString("Date", comment.Date.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
                xml.WriteElementString("Author", comment.Author);
                xml.WriteElementString("Comment", comment.Body);
                xml.WriteEndElement(); // Comment
            }
        }

        xml.WriteStartElement("Viewpoints");
        xml.WriteAttributeString("Guid", group.GroupGuid.ToString("D"));
        xml.WriteElementString("Viewpoint", "viewpoint.bcfv");
        xml.WriteEndElement(); // Viewpoints

        xml.WriteEndElement(); // Markup
        xml.WriteEndDocument();
    }

    private static void WriteGroupViewpointXml(XmlWriter xml, NwcClashGroup group, NwcLengthUnit lengthUnit)
    {
        xml.WriteStartDocument();
        xml.WriteStartElement("VisualizationInfo");
        xml.WriteAttributeString("Guid", group.GroupGuid.ToString("D"));

        // Components selection
        var guids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var clash in group.Clashes)
        {
            if (!string.IsNullOrEmpty(clash.Item1.IfcGuid)) guids.Add(clash.Item1.IfcGuid);
            if (!string.IsNullOrEmpty(clash.Item2.IfcGuid)) guids.Add(clash.Item2.IfcGuid);
        }

        if (guids.Count > 0)
        {
            xml.WriteStartElement("Components");
            xml.WriteStartElement("Selection");
            foreach (var guid in guids)
            {
                xml.WriteStartElement("Component");
                xml.WriteAttributeString("IfcGuid", guid);
                xml.WriteEndElement();
            }
            xml.WriteEndElement(); // Selection
            xml.WriteStartElement("Visibility");
            xml.WriteAttributeString("DefaultVisibility", "true");
            xml.WriteEndElement(); // Visibility
            xml.WriteEndElement(); // Components
        }

        // Camera positioning
        xml.WriteStartElement("PerspectiveCamera");

        var units = group.Clashes.Select(clash => clash.LengthUnit).Distinct().Take(2).ToArray();
        double scale = units is [var unit]
            ? unit.GetMetresPerUnit() ?? lengthUnit.GetMetresPerUnit() ?? 1.0
            : lengthUnit.GetMetresPerUnit() ?? 1.0;
        var target = group.ClashPoint * scale;
        var offset = new Vector3d(8.0, -8.0, 5.0);
        var eye = target + offset;
        var dir = (target - eye).Normalize();

        xml.WriteStartElement("CameraViewPoint");
        xml.WriteElementString("X", eye.X.ToString("0.######", CultureInfo.InvariantCulture));
        xml.WriteElementString("Y", eye.Y.ToString("0.######", CultureInfo.InvariantCulture));
        xml.WriteElementString("Z", eye.Z.ToString("0.######", CultureInfo.InvariantCulture));
        xml.WriteEndElement();

        xml.WriteStartElement("CameraDirection");
        xml.WriteElementString("X", dir.X.ToString("0.######", CultureInfo.InvariantCulture));
        xml.WriteElementString("Y", dir.Y.ToString("0.######", CultureInfo.InvariantCulture));
        xml.WriteElementString("Z", dir.Z.ToString("0.######", CultureInfo.InvariantCulture));
        xml.WriteEndElement();

        xml.WriteStartElement("CameraUpVector");
        xml.WriteElementString("X", "0");
        xml.WriteElementString("Y", "0");
        xml.WriteElementString("Z", "1");
        xml.WriteEndElement();

        xml.WriteElementString("FieldOfView", "60");
        xml.WriteEndElement(); // PerspectiveCamera

        xml.WriteEndElement(); // VisualizationInfo
        xml.WriteEndDocument();
    }
}
