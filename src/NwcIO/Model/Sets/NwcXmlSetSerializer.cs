using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace NwcIO.Model.Sets;

/// <summary>
/// Serializes and deserializes Navisworks Selection Sets and Search Sets to/from the Navisworks
/// "Import/Export Selection Sets" XML exchange structure. Condition <c>test</c>, <c>flags</c>, internal names
/// and value data types are preserved; compatibility with every attribute Navisworks writes has not been
/// verified against a Navisworks-produced export.
/// </summary>
public static class NwcXmlSetSerializer
{
    private const string SchemaLocation = "http://download.autodesk.com/us/navisworks/schemas/nw-exchange-12.0.xsd";

    /// <summary>
    /// Serializes a collection of selection set items (including folders and search sets) to a Navisworks XML file.
    /// </summary>
    /// <exception cref="ArgumentException">Folders nest deeper than 256 levels; the file is not created.</exception>
    public static void Save(IEnumerable<NwcSetItem> sets, string filePath)
    {
        ArgumentNullException.ThrowIfNull(sets);
        ArgumentNullException.ThrowIfNull(filePath);
        var doc = BuildDocument(sets);

        using var fs = File.Create(filePath);
        SaveDocument(doc, fs);
    }

    /// <summary>
    /// Serializes a collection of selection set items to an XML stream.
    /// </summary>
    /// <exception cref="ArgumentException">Folders nest deeper than 256 levels, which <see cref="Read"/> rejects; nothing is written.</exception>
    public static void Write(IEnumerable<NwcSetItem> sets, Stream stream)
    {
        ArgumentNullException.ThrowIfNull(sets);
        ArgumentNullException.ThrowIfNull(stream);
        SaveDocument(BuildDocument(sets), stream);
    }

    /// <summary>Enumerates <paramref name="sets"/> once and builds the exchange document in memory, checking the folder
    /// depth, before anything is written.</summary>
    private static XDocument BuildDocument(IEnumerable<NwcSetItem> sets)
    {

        var root = new XElement("exchange",
            new XAttribute(XNamespace.Xmlns + "xsi", "http://www.w3.org/2001/XMLSchema-instance"),
            new XAttribute(XNamespace.Get("http://www.w3.org/2001/XMLSchema-instance") + "noNamespaceSchemaLocation", SchemaLocation));

        var selectionsets = new XElement("selectionsets");
        root.Add(selectionsets);

        // Serialize each item before the next is requested: a single-pass source may reuse one item. The folder depth
        // is checked as the tree is built, before the stream or a file is touched. A folder's contents are written
        // with one cursor per open folder. Finish each subtree before visiting its next sibling, and keep it
        // detached until then so adding a child does not make LINQ to XML walk all its ancestors.
        var pending = new Stack<(List<NwcSetItem>.Enumerator Children, XElement Element)>();
        foreach (var item in sets)
        {
            var elem = SerializeItem(item, depth: 1, nameof(sets));
            if (item is NwcSelectionSetFolder top) pending.Push((top.Children.GetEnumerator(), elem));
            else selectionsets.Add(elem);
            while (pending.TryPop(out var level))
            {
                if (!level.Children.MoveNext())
                {
                    (pending.TryPeek(out var parent) ? parent.Element : selectionsets).Add(level.Element);
                    continue;
                }
                pending.Push(level);
                var child = level.Children.Current;
                var childElem = SerializeItem(child, pending.Count + 1, nameof(sets));
                if (child is NwcSelectionSetFolder folder) pending.Push((folder.Children.GetEnumerator(), childElem));
                else level.Element.Add(childElem);
            }
        }

        return new XDocument(new XDeclaration("1.0", "UTF-8", null), root);
    }

    private static readonly XmlWriterSettings Settings = new()
    {
        // Indentation would add text to retained value subtrees under xml:space="preserve".
        Indent = false,
        // Preserve carriage returns and other line breaks as read instead of rewriting them to the platform newline.
        NewLineHandling = NewLineHandling.Entitize,
    };

    private static void SaveDocument(XDocument doc, Stream stream)
    {
        using var textWriter = new StreamWriter(stream, Encoding.UTF8, bufferSize: 4096, leaveOpen: true);
        using var writer = XmlWriter.Create(textWriter, Settings);
        doc.Save(writer);
    }

    internal static string SerializeExchangeFragment(IEnumerable<NwcSetItem> sets)
    {
        var doc = BuildDocument(sets);
        var text = new StringBuilder();
        var settings = Settings.Clone();
        settings.ConformanceLevel = ConformanceLevel.Fragment;
        using (var writer = XmlWriter.Create(text, settings))
        {
            doc.Root!.WriteTo(writer);
        }
        return text.ToString();
    }

    /// <summary>
    /// Parses Navisworks Selection Sets XML from a file on disk.
    /// </summary>
    public static IReadOnlyList<NwcSetItem> Open(string filePath)
    {
        ArgumentNullException.ThrowIfNull(filePath);
        using var fs = File.OpenRead(filePath);
        return Read(fs);
    }

    /// <summary>
    /// Parses Navisworks Selection Sets XML from a stream.
    /// </summary>
    /// <exception cref="System.Xml.XmlException">The stream is not well-formed XML.</exception>
    /// <exception cref="InvalidDataException">Folders nest deeper than 256 levels.</exception>
    public static IReadOnlyList<NwcSetItem> Read(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return ReadExchange(XDocument.Load(stream).Root);
    }

    internal static IReadOnlyList<NwcSetItem> ReadExchange(XElement? exchange)
    {
        var setsContainer = exchange?.Element("selectionsets");
        if (setsContainer is null) return Array.Empty<NwcSetItem>();

        // A folder's contents are read with a stack of their own rather than a call per level, each of which put a
        // frame on the stack. It holds one cursor per open folder, so items are read in document order and the first
        // fault in the file is the one reported.
        var list = new List<NwcSetItem>();
        var pending = new Stack<(IEnumerator<XElement> Children, NwcSelectionSetFolder Folder)>();
        foreach (var elem in setsContainer.Elements())
        {
            var item = DeserializeItem(elem, depth: 1);
            if (item is not null)
            {
                list.Add(item);
            }
            if (item is NwcSelectionSetFolder top) pending.Push((elem.Elements().GetEnumerator(), top));
            while (pending.TryPop(out var level))
            {
                if (!level.Children.MoveNext()) continue;
                pending.Push(level);
                var child = level.Children.Current;
                if (child.Name.LocalName is "viewfolder" or "selectionset"
                    && DeserializeItem(child, pending.Count + 1) is { } childItem)
                {
                    level.Folder.Children.Add(childItem);
                    if (childItem is NwcSelectionSetFolder folder) pending.Push((child.Elements().GetEnumerator(), folder));
                }
            }
        }

        return list;
    }

    // One item's own element, a folder's without its contents; the reader rejects folders deeper than MaxFolderDepth,
    // so the writer refuses them.
    private static XElement SerializeItem(NwcSetItem item, int depth, string paramName)
    {
        if (item is NwcSelectionSetFolder folder)
        {
            if (depth > MaxFolderDepth)
                throw new ArgumentException($"Selection set folders nest deeper than {MaxFolderDepth} levels, which the reader rejects.", paramName);

            var folderElem = new XElement("viewfolder",
                new XAttribute("name", folder.Name),
                new XAttribute("guid", folder.SetGuid.ToString()));

            if (!string.IsNullOrEmpty(folder.Comment))
            {
                folderElem.Add(new XElement("comments", new XElement("comment", folder.Comment)));
            }

            return folderElem;
        }

        if (item is NwcSearchSet searchSet)
        {
            var setElem = new XElement("selectionset",
                new XAttribute("name", searchSet.Name),
                new XAttribute("guid", searchSet.SetGuid.ToString()));

            if (!string.IsNullOrEmpty(searchSet.Comment))
            {
                setElem.Add(new XElement("comments", new XElement("comment", searchSet.Comment)));
            }

            var findspec = new XElement("findspec",
                new XAttribute("mode", searchSet.MatchAllConditions ? "all" : "any"),
                new XAttribute("disjoint", "0"));

            var conditions = new XElement("conditions");
            foreach (var c in searchSet.Conditions)
            {
                string testOp = c.UnrecognizedTest ?? NwcSearchOperatorFormat.Format(c.Operator);

                var condElem = new XElement("condition", new XAttribute("test", testOp));
                if (!string.IsNullOrEmpty(c.Flags))
                {
                    condElem.Add(new XAttribute("flags", c.Flags));
                }

                condElem.Add(new XElement("category", NameElement(c.Category, c.InternalCategory)));
                condElem.Add(new XElement("property", NameElement(c.Property, c.InternalProperty)));
                if (c.UnrecognizedTest is not null && c.OriginalValueElement is not null
                    && c.Value == c.OriginalValueText && c.ValueType == c.OriginalValueType)
                {
                    condElem.Add(new XElement(c.OriginalValueElement));
                }
                else if (c.UnrecognizedTest is null || c.HasValueElement || c.Value.Length > 0)
                {
                    condElem.Add(new XElement("value",
                        new XElement("data", new XAttribute("type", string.IsNullOrEmpty(c.ValueType) ? "wstring" : c.ValueType), c.Value)));
                }

                conditions.Add(condElem);
            }

            findspec.Add(conditions);
            setElem.Add(findspec);
            return setElem;
        }

        if (item is NwcSelectionSet selectionSet)
        {
            var setElem = new XElement("selectionset",
                new XAttribute("name", selectionSet.Name),
                new XAttribute("guid", selectionSet.SetGuid.ToString()));

            if (!string.IsNullOrEmpty(selectionSet.Comment))
            {
                setElem.Add(new XElement("comments", new XElement("comment", selectionSet.Comment)));
            }

            if (selectionSet.NodeIds.Count > 0 || selectionSet.NodePaths.Count > 0)
            {
                var paths = new XElement("paths");
                foreach (int id in selectionSet.NodeIds)
                {
                    paths.Add(new XElement("path", new XElement("node", id.ToString(System.Globalization.CultureInfo.InvariantCulture))));
                }
                foreach (string path in selectionSet.NodePaths)
                {
                    paths.Add(new XElement("path", new XElement("nodepath", path)));
                }
                setElem.Add(paths);
            }

            return setElem;
        }

        return new XElement("selectionset", new XAttribute("name", item.Name));
    }

    private static XElement NameElement(string name, string? internalName)
    {
        var element = new XElement("name", name);
        if (!string.IsNullOrEmpty(internalName))
        {
            element.Add(new XAttribute("internal", internalName));
        }

        return element;
    }

    private static XElement CopyValueElement(XElement value)
    {
        var copy = new XElement(value);
        XName space = XNamespace.Xml + "space";
        if (copy.Attribute(space) is null)
        {
            // The retained value is detached from the ancestors that set its whitespace handling.
            for (var parent = value.Parent; parent is not null; parent = parent.Parent)
            {
                if (parent.Attribute(space) is { } inherited)
                {
                    copy.SetAttributeValue(space, inherited.Value);
                    break;
                }
            }
        }
        return copy;
    }

    // The trees that hold folders are walked recursively later; past this depth a file is rejected instead of
    // overflowing the stack, which no caller could catch.
    internal const int MaxFolderDepth = 256;

    /// <summary>Marks the exception for folders nested past <see cref="MaxFolderDepth"/>, which a document reports
    /// instead of skipping the sets quietly as it does for a stream that is no set XML.</summary>
    internal const string NestingTooDeep = "NwcIO.SelectionSetNestingTooDeep";

    private static NwcSetItem? DeserializeItem(XElement elem, int depth)
    {

        string name = elem.Attribute("name")?.Value ?? string.Empty;
        string? guidStr = elem.Attribute("guid")?.Value;
        _ = Guid.TryParse(guidStr, out var guid);

        string? comment = elem.Element("comments")?.Element("comment")?.Value;

        if (elem.Name.LocalName.Equals("viewfolder", StringComparison.OrdinalIgnoreCase))
        {
            if (depth > MaxFolderDepth)
            {
                var error = new InvalidDataException($"Selection set folders nest deeper than {MaxFolderDepth} levels.");
                error.Data[NestingTooDeep] = true;
                throw error;
            }

            // Its contents are read by the caller
            return new NwcSelectionSetFolder(name)
            {
                SetGuid = guid != Guid.Empty ? guid : Guid.NewGuid(),
                Comment = comment,
            };
        }

        if (elem.Name.LocalName.Equals("selectionset", StringComparison.OrdinalIgnoreCase))
        {
            var findspec = elem.Element("findspec");
            if (findspec is not null)
            {
                // Search Set
                bool matchAll = (findspec.Attribute("mode")?.Value ?? "all").Equals("all", StringComparison.OrdinalIgnoreCase);
                var searchSet = new NwcSearchSet(name)
                {
                    SetGuid = guid != Guid.Empty ? guid : Guid.NewGuid(),
                    Comment = comment,
                    MatchAllConditions = matchAll,
                };

                var conditionsElem = findspec.Element("conditions");
                if (conditionsElem is not null)
                {
                    foreach (var cElem in conditionsElem.Elements("condition"))
                    {
                        var categoryElem = cElem.Element("category")?.Element("name");
                        var propertyElem = cElem.Element("property")?.Element("name");
                        string category = categoryElem?.Value ?? "Item";
                        string property = propertyElem?.Value ?? "Name";
                        var valueNode = cElem.Element("value");
                        var valueElem = valueNode?.Element("data");
                        string val = valueElem?.Value ?? string.Empty;
                        string valueType = valueElem?.Attribute("type")?.Value ?? "wstring";

                        string? test = cElem.Attribute("test")?.Value;
                        bool known = NwcSearchOperatorFormat.TryParse(test, out var op);

                        searchSet.Conditions.Add(new NwcSearchCondition(category, property, op, val)
                        {
                            Flags = cElem.Attribute("flags")?.Value,
                            InternalCategory = categoryElem?.Attribute("internal")?.Value,
                            InternalProperty = propertyElem?.Attribute("internal")?.Value,
                            ValueType = valueType,
                            // Kept as read, so that the set keeps its meaning when it is written back
                            UnrecognizedTest = known ? null : test,
                            HasValueElement = valueNode is not null,
                            OriginalValueElement = known || valueNode is null ? null : CopyValueElement(valueNode),
                            OriginalValueText = known ? null : val,
                            OriginalValueType = known ? null : valueType,
                        });
                    }
                }

                return searchSet;
            }

            // Explicit Selection Set
            var selectionSet = new NwcSelectionSet(name)
            {
                SetGuid = guid != Guid.Empty ? guid : Guid.NewGuid(),
                Comment = comment,
            };

            var pathsElem = elem.Element("paths");
            if (pathsElem is not null)
            {
                foreach (var pElem in pathsElem.Elements("path"))
                {
                    string? nodeVal = pElem.Element("node")?.Value;
                    if (int.TryParse(nodeVal, out int nodeId))
                    {
                        selectionSet.NodeIds.Add(nodeId);
                    }
                    string? pathVal = pElem.Element("nodepath")?.Value;
                    if (!string.IsNullOrEmpty(pathVal))
                    {
                        selectionSet.NodePaths.Add(pathVal);
                    }
                }
            }

            return selectionSet;
        }

        return null;
    }
}
