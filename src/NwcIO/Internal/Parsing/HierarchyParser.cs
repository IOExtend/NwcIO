using System.Buffers.Binary;
using System.Globalization;
using NwcIO.Internal;
using NwcIO.Model;

namespace NwcIO.Internal.Parsing;

/// <summary>
/// Strict reader of the <c>LcOpNwdLogicalHierarchy</c> object graph (docs/format-notes.md §2.2). The stored nodes form a DAG; it is
/// expanded into one <see cref="NwcNode"/> per occurrence in depth-first preorder, the order fragments index (docs/format-notes.md §2.2).
/// </summary>
internal static class HierarchyParser
{
    // shortcut: fixed cap on expanded node occurrences against crafted DAGs (real files stay near 1M); raise it if a real model needs more
    public const int MaxExpandedNodes = 1 << 23;

    // Every occurrence copies its node's property and tab references, about 1 GiB at the default cap.
    public const int DefaultMaxExpandedPropertyReferences = 1 << 27;

    private const string Segment = "LcOpNwdLogicalHierarchy";
    private const string PropsSegment = "LcOaPartitionProps";

    // Attribute bodies other than classes 86 and 31 are parsed and dropped.
    private static readonly object Dropped = new();

    // Slot families as observed (docs/format-notes.md §2.2).
    private static ReadOnlySpan<int> TopLevelClasses => [53, 32];

    private static ReadOnlySpan<int> TopLevelClassesWithoutPropertyStreams => [22, 53, 32];

    private static ReadOnlySpan<int> ChildClasses => [22, 53];
    private static ReadOnlySpan<int> PartitionChildClasses => [22, 53, 32];

    private static ReadOnlySpan<int> UsernameClasses => [52];

    private static ReadOnlySpan<int> AttributeClasses => [86, 31, 40, 41, 39, 79, 200, 66, 97];

    private static ReadOnlySpan<int> NodeAssetClasses => [182, 185];
    private static ReadOnlySpan<int> PartitionLightClasses => [27, 28, 29];

    private static ReadOnlySpan<int> PartitionRootClasses => [86, 79, 66, 70, 76, 92, 97, 98, 180];

    private static ReadOnlySpan<int> KnownClasses => [53, 22, 32, 52, 86, 31, 40, 41, 39, 79, 200, 185];

    public static NwcLengthUnit ReadStandalonePartitionUnit(byte[] data)
    {
        int? unit = null;
        // Publish attributes and light assets have release-specific bodies. Check the
        // surrounding node and trailer framing without interpreting those bodies.
        const string segment = "LcOpNwdPartition";
        const int maxMetadataBytes = 64 * 1024;
        var root = new LcObjectReader(data, segment);
        int attributeCount = 0;
        root.ReadPointer([32], _ =>
        {
            root.ReadString();
            root.ReadString();
            root.ReadPointer(UsernameClasses, _ =>
            {
                root.ReadString();
                if (root.ReadString() != "LcOaPartition")
                {
                    throw root.Fail("standalone partition username is not LcOaPartition");
                }
                return Dropped;
            }, allowNull: false, allowBackReference: false);
            root.ReadInt32(); // node flags
            if (root.ReadInt32() < 0)
            {
                throw root.Fail("negative standalone partition element index");
            }
            attributeCount = root.ReadCount(sizeof(int));
            return Dropped;
        }, allowNull: false, allowBackReference: false);

        for (int position = Math.Max(root.Position, (data.Length - maxMetadataBytes + 3) & ~3);
            position <= data.Length - 12; position += 4)
        {
            if (!StartsWithPartitionLoader(data.AsSpan(position)))
            {
                continue;
            }

            var reader = new LcObjectReader(data, segment, position);
            int code;
            try
            {
                code = ReadStandalonePartitionSourceMetadata(reader);
                reader.ReadEnd();
            }
            catch (InvalidDataException)
            {
                continue;
            }

            if (!HasStandaloneTrailerPrefix(data, root.Position, attributeCount, root.Next, position))
            {
                continue;
            }

            if (unit is not null)
            {
                return NwcLengthUnit.Unknown;
            }

            unit = code;
        }

        return unit switch
        {
            0 => NwcLengthUnit.Meters,
            1 => NwcLengthUnit.Centimeters,
            2 => NwcLengthUnit.Millimeters,
            3 => NwcLengthUnit.Feet,
            4 => NwcLengthUnit.Inches,
            5 => NwcLengthUnit.Yards,
            6 => NwcLengthUnit.Kilometers,
            7 => NwcLengthUnit.Miles,
            8 => NwcLengthUnit.Micrometers,
            9 => NwcLengthUnit.Mils,
            10 => NwcLengthUnit.Microinches,
            _ => NwcLengthUnit.Unknown,
        };
    }

    private static bool HasStandaloneTrailerPrefix(
        byte[] data, int nodeEnd, int attributeCount, int nextObject, int metadataStart)
    {
        int tail = metadataStart - (3 * sizeof(double) + sizeof(int));
        if (tail < nodeEnd || (tail & 7) != 0)
        {
            return false;
        }
        for (int i = 0; i < 3; i++)
        {
            if (!double.IsFinite(BinaryPrimitives.ReadDoubleLittleEndian(data.AsSpan(tail + i * sizeof(double)))))
            {
                return false;
            }
        }

        int first = nodeEnd + attributeCount * sizeof(int);
        int last = attributeCount == 0 ? Math.Min(nodeEnd, tail - 8) : tail - 8;
        for (int start = first; start <= last; start += 4)
        {
            var prefix = data.AsSpan(start, tail - start);
            int lightCount = BinaryPrimitives.ReadInt32LittleEndian(prefix[4..]);
            if (BinaryPrimitives.ReadInt32LittleEndian(prefix) != 2 || lightCount < 0)
            {
                continue;
            }
            if (lightCount == 0)
            {
                if (prefix.Length == 8 || (prefix.Length == 12 && BinaryPrimitives.ReadInt32LittleEndian(prefix[8..]) == 0))
                {
                    return true;
                }
                continue;
            }

            if (prefix.Length < 20 || lightCount > (prefix.Length - 8) / 8
                || BinaryPrimitives.ReadInt32LittleEndian(prefix[12..]) != 27)
            {
                continue;
            }

            int lightId = BinaryPrimitives.ReadInt32LittleEndian(prefix[8..]);
            if (lightId >= nextObject && lightId - nextObject <= (start - nodeEnd) / 8
                && HasCompleteStandaloneLights(data, start + 8, tail, lightId, lightCount))
            {
                return true;
            }
        }
        return false;
    }

    private static bool HasCompleteStandaloneLights(byte[] data, int start, int end, int firstId, int count)
    {
        // Earlier opaque attributes can advance object IDs but cannot supply a light back-reference.
        var reader = new LcObjectReader(data, "LcOpNwdPartition", start, firstId);
        object ReadAsset(int cls) => cls switch
        {
            182 => LegacyAppearanceAssetParser.ReadAsset(reader, ReadAsset),
            183 => LegacyAppearanceAssetParser.ReadSchema(reader, ReadAsset),
            _ => ReadMaterialJson(reader),
        };
        int light = 0;
        object ReadLight(int _)
        {
            if (reader.ReadInt32() != 1)
            {
                throw reader.Fail("class-27 light marker is not 1");
            }

            bool hasAsset = reader.PeekInt32() is not (-1 or 0 or 1);
            if (hasAsset)
            {
                reader.ReadPointer(NodeAssetClasses, ReadAsset, allowNull: false);
            }
            else
            {
                reader.ReadInt32();
            }

            for (int i = 0; i < 12; i++) reader.ReadDouble();
            // A new class-27 light can start in place of the thirteenth value.
            // Only an asset light may omit that value at the end of the list.
            bool shortLight = light + 1 < count
                ? reader.NextWordsAre([reader.Next, 27, 1])
                : hasAsset && reader.Position == end;
            if (!shortLight)
            {
                reader.ReadDouble();
            }

            return Dropped;
        }

        try
        {
            Func<int, object> readLight = ReadLight;
            for (; light < count; light++)
            {
                reader.ReadPointer([27], readLight, allowNull: false);
            }

            return reader.Position == end || (reader.Position == end - 4 && reader.ReadInt32() == 0);
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    // The loaders whose standalone partition declares a trusted length unit.
    private static bool StartsWithPartitionLoader(ReadOnlySpan<byte> data)
    {
        if (!TryReadLoaderName(data, out var name))
        {
            return false;
        }

        if (name.SequenceEqual("nwexportdbx"u8) || name.SequenceEqual("nwexportrevit"u8)
            || name.SequenceEqual("LcNwcLoaderPlugin:lcldskp"u8))
        {
            return true;
        }

        return name.SequenceEqual("LcNwcLoaderPlugin:lclddwg"u8) || name.SequenceEqual("LcNwcLoaderPlugin:lcldrvm"u8)
            || name.SequenceEqual("LcNwcLoaderPlugin:lcldvue"u8) || name.SequenceEqual("LcNwcLoaderPlugin:lcldrevit"u8)
            || IsNameWithPrefix(name, "lcodp"u8);
    }

    // Any loader name. This only tells where a partition's metadata starts; the string itself is not interpreted.
    private static bool StartsWithLoaderName(ReadOnlySpan<byte> data) =>
        TryReadLoaderName(data, out var name)
        && (IsNameWithPrefix(name, "LcNwcLoaderPlugin:"u8) || IsNameWithPrefix(name, "lcodp"u8) || IsNameWithPrefix(name, "nwexport"u8));

    private static bool TryReadLoaderName(ReadOnlySpan<byte> data, out ReadOnlySpan<byte> name)
    {
        name = default;
        if (!BinaryPrimitives.TryReadInt32LittleEndian(data, out int length)
            || length is < 6 or > 64 || length > data.Length - sizeof(int))
        {
            return false;
        }

        name = data.Slice(sizeof(int), length);
        return true;
    }

    private static bool IsNameWithPrefix(ReadOnlySpan<byte> name, ReadOnlySpan<byte> prefix)
    {
        if (name.Length <= prefix.Length || !name.StartsWith(prefix))
        {
            return false;
        }

        foreach (byte value in name[prefix.Length..])
        {
            if (!char.IsAsciiLetterOrDigit((char)value) && value != (byte)'_')
            {
                return false;
            }
        }
        return true;
    }

    private static int ReadStandalonePartitionSourceMetadata(LcObjectReader reader)
    {
        reader.ReadString();
        int version = reader.ReadInt32();
        int linearUnit = reader.ReadInt32();
        int angularUnit = reader.ReadInt32();
        if (version <= 0 || angularUnit is not (0 or 1))
        {
            throw reader.Fail("invalid source version or angular unit");
        }

        for (int i = 0; i < 6; i++) reader.ReadDouble();
        reader.ReadInt32();
        reader.ReadString();
        reader.ReadInt32();
        reader.ReadString();
        for (int i = 0; i < 7; i++) reader.ReadDouble();
        reader.ReadInt32();
        reader.ReadInt32();
        return linearUnit;
    }

    /// <param name="includeProperties">False leaves every node's properties empty; the class-86 bodies are still read and checked.</param>
    /// <param name="guids">The <c>LcOpGuidStore</c> table that element indices point into; null is an empty table.</param>
    /// <param name="partitionProps">
    /// Gives the <c>LcOaPartitionProps</c> root streams, its table of contents excluded. Called at most once to
    /// distinguish a legacy header or validate the roots. Null means there is no segment; an empty list means no streams.
    /// </param>
    /// <param name="maxExpandedPropertyReferences">Caps the sum of property records and tabs across all node occurrences.</param>
    /// <returns>The nodes in preorder; [0] is the synthetic root (Id 0, Name <paramref name="rootName"/>, Class "Model", Tag 0).</returns>
    public static IReadOnlyList<NwcNode> Read(
        byte[] data,
        string rootName,
        bool includeProperties = true,
        IReadOnlyList<Guid>? guids = null,
        Func<IReadOnlyList<byte[]>?>? partitionProps = null,
        int maxExpandedPropertyReferences = DefaultMaxExpandedPropertyReferences,
        SharedNodeTable? sharedNodes = null)
    {
        guids ??= [];
        var (top, total) = ReadStored(data, guids.Count, partitionProps, maxExpandedPropertyReferences, sharedNodes);
        return Expand(top, rootName, total, includeProperties, guids);
    }

    /// <summary>Like <see cref="Read"/>, but gives each node to <paramref name="handler"/> after all checks instead of building the tree.
    /// The checks keep only where each tab starts. Its properties are read again for the callback, and kept only if they come up again.</summary>
    /// <param name="visibility">Called with the node count before the first node; gives the hidden flags to deliver by node id.</param>
    public static void Visit(byte[] data, string rootName, bool includeProperties, IReadOnlyList<Guid> guids,
        Func<IReadOnlyList<byte[]>?> partitionProps, int maxExpandedPropertyReferences, SharedNodeTable? sharedNodes,
        NwcNodeOccurrenceHandler handler, CancellationToken cancellationToken,
        Func<long, IReadOnlyDictionary<int, bool>?>? visibility = null)
    {
        var (top, total) = ReadStored(data, guids.Count, partitionProps, maxExpandedPropertyReferences, sharedNodes, materializeProperties: false);
        Walk(top, rootName, includeProperties, guids, handler, cancellationToken, visibility?.Invoke(total));
    }

    // Streaming needs only the expanded leaf ids and inherited names. Validate property bodies without materializing their values.
    // Null marks a non-leaf (including the synthetic root); an unnamed leaf has the empty string.
    internal static string?[] ReadLeafMaterials(byte[] data, int guidCount, Func<IReadOnlyList<byte[]>?> partitionProps,
        int maxExpandedPropertyReferences, SharedNodeTable? sharedNodes, CancellationToken cancellationToken)
    {
        // No occurrence replays the tabs here, so the checked tabs keep no stream positions.
        var (top, total) = ReadStored(data, guidCount, partitionProps, maxExpandedPropertyReferences, sharedNodes,
            materializeProperties: false, keepStoredTabs: false);
        var leaves = new string?[total];
        int id = 0;
        Visit(top, "");
        return leaves;

        // Measure has already bounded the expanded height and node count.
        void Visit(Node[] children, string inherited)
        {
            foreach (var node in children)
            {
                cancellationToken.ThrowIfCancellationRequested();
                id++;
                string name = node.MaterialName ?? inherited;
                if (node.Tag == 22)
                    leaves[id] = name;
                else
                    Visit(node.Children, name);
            }
        }
    }

    private static (Node[] Top, long Total) ReadStored(byte[] data, int guidCount, Func<IReadOnlyList<byte[]>?>? partitionProps,
        int maxExpandedPropertyReferences, SharedNodeTable? sharedNodes, bool materializeProperties = true, bool keepStoredTabs = true)
    {
        bool withoutPropertyCounts = false;
        if (data.Length >= 4 * sizeof(int)
            && BinaryPrimitives.ReadInt32LittleEndian(data) == 100
            && BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(4)) > 0
            && BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(8)) == 101
            && BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(12)) == 32)
        {
            // Legacy partition hierarchies can start directly at [root][count][partition pointer].
            // An absent or empty property segment permits that form; a modern table still takes precedence.
            var roots = partitionProps?.Invoke();
            withoutPropertyCounts = roots is not { Count: > 0 };
            partitionProps = () => roots;
        }

        return new Parser(CreateReader(data, Segment, materializeProperties), guidCount, partitionProps ?? (() => null),
            maxExpandedPropertyReferences, sharedNodes, materializeProperties, keepStoredTabs).ReadStream(withoutPropertyCounts);
    }

    // Without properties, names and tabs keep only their positions until something refers back to them.
    private static LcObjectReader CreateReader(byte[] data, string segment, bool materializeProperties) => materializeProperties
        ? new(data, segment)
        : new(data, segment, rereadableClasses: [52, 86, 66, 70, 76, 98], keepReferenced: true);

    /// <summary>Reads a class-185 body (material JSON with embedded files, docs/format-notes.md §2.2), which the fragments stream holds too.</summary>
    internal static object ReadMaterialJson(LcObjectReader reader, bool readTexture = false)
    {
        string? json = null;
        if (readTexture)
        {
            json = reader.ReadString();
        }
        else
        {
            reader.SkipString();
        }

        reader.SkipString();
        int count = reader.ReadCount(12);
        for (int i = 0; i < count; i++)
        {
            reader.SkipString();
            int embedded = reader.ReadInt32();
            if (embedded is not (0 or 1))
            {
                throw reader.Fail($"class-185 item flag {embedded} is neither 0 nor 1");
            }

            reader.SkipString();
            if (embedded == 1)
            {
                reader.SkipString();
                reader.SkipPadded(reader.ReadInt64());
            }
        }

        return readTexture && MaterialTextureParser.ReadDiffusePath(json) is { } path ? path : Dropped;
    }

    // IFC_GUID (-1019000) of the element's own tab, when it has the IFC form: 22 characters of the IFC alphabet, the first 0-3 (128 bits).
    private static string? IfcParameter(List<NwcPropertyTab> tabs)
    {
        foreach (var tab in tabs)
        {
            foreach (var record in tab.Properties)
            {
                if (IsIfcParameter(record))
                {
                    return IsIfcGlobalId(record.Value) ? record.Value : null;
                }
            }
        }

        return null;
    }

    private static bool IsIfcParameter(NwcPropertyRecord record) =>
        record.TabInternalName == "LcRevitData_Element" && record.InternalName == "lcldrevit_parameter_-1019000" && record.ValueType == 4;

    private static bool IsIfcGlobalId(string? text) =>
        text is { Length: 22 } && text[0] is >= '0' and <= '3' && text.All(c => c is (>= '0' and <= '9') or (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or '_' or '$');

    internal static string? FindSourceIfcGlobalId(List<NwcPropertyTab> tabs)
    {
        string? id = null;
        foreach (var tab in tabs)
        {
            if (!IsSourceIfcTab(tab))
            {
                continue;
            }

            foreach (var record in tab.Properties)
            {
                if (!IsSourceIfcRecord(record))
                {
                    continue;
                }

                if (id is not null && id != record.Value)
                {
                    return null;
                }

                id = record.Value;
            }
        }

        return id;
    }

    // Type and property-set tabs also use the GlobalId key for their own IFC objects.
    private static bool IsSourceIfcTab(NwcPropertyTab tab) => tab.InternalName == "lcatfconsumer_Element_tab";

    private static bool IsSourceIfcRecord(NwcPropertyRecord record) =>
        record.InternalName is "lcatfconsumer_parameter_GlobalId" or "lcatfconsumer_parameter_IfcGUID" &&
        record.ValueType is 4 or 9 && IsIfcGlobalId(record.Value);

    // The records of a tab that IfcParameter and FindSourceIfcGlobalId use, in order; null without any. Both give the same
    // answer for these parts in slot order as for the whole tabs.
    private static NwcPropertyTab? IdentityPart(NwcPropertyTab tab)
    {
        bool source = IsSourceIfcTab(tab);
        NwcPropertyRecord[] records = [.. tab.Properties.Where(r => IsIfcParameter(r) || (source && IsSourceIfcRecord(r)))];
        return records.Length == 0 ? null : new NwcPropertyTab { Name = tab.Name, InternalName = tab.InternalName, Properties = records };
    }

    internal static string FormatUnixSeconds(long unixSeconds)
    {
        try
        {
            return DateTimeOffset.FromUnixTimeSeconds(unixSeconds).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        }
        catch (ArgumentOutOfRangeException)
        {
            return unixSeconds.ToString(CultureInfo.InvariantCulture);
        }
    }

    private static List<NwcNode> Expand(Node[] top, string rootName, long total, bool includeProperties, IReadOnlyList<Guid> guids)
    {
        var nodes = new List<NwcNode>((int)total);
        Walk(top, rootName, includeProperties, guids, Add, CancellationToken.None);
        return nodes;

        void Add(NwcNodeOccurrence item)
        {
            var node = item.Stored;
            var parent = item.ParentId is int parentId ? nodes[parentId] : null;
            var occurrence = new NwcNode
            {
                Id = item.Id,
                Name = node.Name,
                Class = node.Class,
                Tag = node.Tag,
                IsHidden = node.IsHidden,
                Parent = parent,
                MaterialName = node.MaterialName ?? parent?.MaterialName,
                Transform = node.Transform,
                SourceIfcGlobalId = item.SourceIfcGlobalId,
                IsElement = item.IsElement,
                IsLinkPlacement = item.IsLinkPlacement,
                ElementGuid = item.ElementGuid,
                IfcGlobalId = item.IfcGlobalId,
            };
            if (includeProperties && node.Tabs is { } tabs)
            {
                occurrence.PropertyTabs.AddRange(tabs);
                int propertyCount = (int)node.OwnProperties - tabs.Count;
                if (propertyCount > 0)
                {
                    var properties = occurrence.Properties;
                    properties.EnsureCapacity(propertyCount);
                    foreach (var tab in tabs)
                    {
                        properties.AddRange(tab.Properties);
                    }
                }
            }

            if (includeProperties && node.Hyperlinks is { } hyperlinks)
            {
                occurrence.Hyperlinks.AddRange(hyperlinks);
            }

            nodes.Add(occurrence);
            occurrence.Element = item.ElementId is int elementId ? nodes[elementId] : null;
            if (parent is null)
            {
                return; // the synthetic root
            }

            parent.Children.Add(occurrence);
            if (item.IsLinkPlacement)
            {
                // Mark one model root for the whole placed subtree: the element itself when it is a
                // direct child, otherwise the highest group below the linking element or the root.
                NwcNode linkRoot = parent;
                while (linkRoot.Parent is not null && linkRoot.Parent.Id != 0 && !linkRoot.Parent.IsElement)
                {
                    linkRoot = linkRoot.Parent;
                }

                if (ReferenceEquals(linkRoot, parent) && (parent.Id == 0 || parent.IsElement))
                {
                    occurrence.IsLinkRoot = true;
                }
                else
                {
                    linkRoot.IsLinkRoot = true;
                }
            }
        }
    }

    // Preorder with an explicit stack: the synthetic root, then children in stored order, a back-referenced subtree walked again in full.
    private static void Walk(Node[] top, string rootName, bool includeProperties, IReadOnlyList<Guid> guids,
        NwcNodeOccurrenceHandler handler, CancellationToken cancellationToken, IReadOnlyDictionary<int, bool>? visibility = null)
    {
        var root = new Node(0, rootName, "Model", 0, false, null, null, null, null, null, 0, top, 0, 0, 0);
        // -1 is no node: nullable ids would grow every pending entry by half.
        var firstByX = new Dictionary<int, (int Id, int ParentId)>();
        var pending = new Stack<(Node Node, int ParentId, int ElementId)>();
        pending.Push((root, -1, -1));
        for (int id = 0; pending.TryPop(out var item); id++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (node, parentId, elementId) = item;
            // With properties, the occurrence gets the tabs, and a repeated node keeps them. Without properties the tabs only serve
            // the IFC identities: each is decoded, reduced to the records they use and dropped.
            var tabs = includeProperties ? node.Tabs ?? (node.StoredTabs is { } stored ? ReadTabs(node, stored) : null) : null;
            List<NwcPropertyTab>? identityTabs = null;
            string? sourceIfcGlobalId = null;
            if (!includeProperties && (node.Tabs is not null || node.StoredTabs is not null))
            {
                bool needsIfc = node.X != 0 && !firstByX.ContainsKey(node.X);
                if (needsIfc || !node.SourceIfcGlobalIdKnown)
                {
                    identityTabs = node.Tabs ?? ReadIdentityTabs(node.StoredTabs!);
                }

                sourceIfcGlobalId = node.SourceIfcGlobalIdOf(identityTabs);
            }

            bool isLinkPlacement = false;
            Guid? elementGuid = null;
            string? ifcGlobalId = null;

            // X > 0 marks an element node (docs/format-notes.md §2.2). The exporter writes some elements as two sibling nodes with one X;
            // the first is the element and the second points to it. One X under different parents is a placed (linked) model:
            // it stays in the tree, and the adapter can put each placement in its own scene model.
            if (node.X != 0)
            {
                if (firstByX.TryGetValue(node.X, out var first))
                {
                    elementId = first.Id;
                    isLinkPlacement = first.ParentId != parentId;
                }
                else
                {
                    elementId = id;
                    elementGuid = guids[node.X - 1];
                    var readable = includeProperties ? tabs : identityTabs;
                    ifcGlobalId = (readable is null ? null : IfcParameter(readable)) ?? IfcGuid.ToIfcGuid(elementGuid.Value);
                    firstByX.Add(node.X, (id, parentId));
                }
            }

            bool isHidden = visibility is not null && visibility.TryGetValue(id, out bool shown) ? shown : node.IsHidden;
            handler(new NwcNodeOccurrence(id, parentId < 0 ? null : parentId, elementId < 0 ? null : elementId, node, tabs, includeProperties,
                isHidden, isLinkPlacement, elementGuid, ifcGlobalId, sourceIfcGlobalId));
            for (int i = node.Children.Length - 1; i >= 0; i--)
            {
                node.Children[i].IsRepeated |= node.IsRepeated;
                pending.Push((node.Children[i], id, elementId));
            }
        }

        // Only what comes up again is kept, so every tab is read once here.
        static List<NwcPropertyTab> ReadTabs(Node node, StoredTab[] stored)
        {
            var tabs = new List<NwcPropertyTab>(stored.Length);
            foreach (var tab in stored)
            {
                tabs.Add(tab.Owner.ReadTab(tab));
            }

            if (node.IsRepeated)
            {
                node.Tabs = tabs;
            }

            return tabs;
        }

        // Without properties, the identity parts of the tabs in slot order; no decoded tab is kept, even on a repeated node.
        static List<NwcPropertyTab> ReadIdentityTabs(StoredTab[] stored)
        {
            var parts = new List<NwcPropertyTab>();
            foreach (var tab in stored)
            {
                if (tab.Owner.ReadIdentityTab(tab) is { } part)
                {
                    parts.Add(part);
                }
            }

            return parts;
        }
    }

    // A stored node object; a back-referenced one is shared, so it can expand to several NwcNodes. Tabs holds one reference per
    // property tab slot, a back-referenced tab being the same object, so tabs and records are copied only by Expand, after the caps passed.
    // StoredTabs replaces Tabs when the properties were only checked: Walk reads them for each occurrence.
    // OwnProperties counts the records plus one per tab slot, the references each occurrence copies. MaterialName is the name of the
    // node's first class-31 slot ("" for a null name), null without one.
    internal sealed record Node(
        int Tag,
        string Name,
        string Class,
        int X,
        bool IsHidden,
        string? MaterialName,
        NwcTransform? Transform,
        List<NwcPropertyTab>? Tabs,
        StoredTab[]? StoredTabs,
        List<NwcHyperlink>? Hyperlinks,
        long OwnProperties,
        Node[] Children,
        long Size,
        long PropertyReferences,
        int Height)
    {
        // Walk sets it on a repeated node.
        public List<NwcPropertyTab>? Tabs { get; set; } = Tabs;

        // A slot refers back to this node; Walk passes it on to the nodes below.
        public bool IsRepeated { get; set; }

        private bool _sourceIfcGlobalIdKnown;
        private string? _sourceIfcGlobalId;

        // The tabs of a stored node are the same for every occurrence, so the source id is found once, a null result included.
        // Null tabs give no answer and leave the cache unset.
        public string? SourceIfcGlobalIdOf(List<NwcPropertyTab>? tabs)
        {
            if (!_sourceIfcGlobalIdKnown && tabs is not null)
            {
                _sourceIfcGlobalId = FindSourceIfcGlobalId(tabs);
                _sourceIfcGlobalIdKnown = true;
            }

            return _sourceIfcGlobalId;
        }

        public bool SourceIfcGlobalIdKnown => _sourceIfcGlobalIdKnown;
    }

    // A class-52 object: display name and internal name.
    private sealed record Username(int Id, string? Display, string? Internal);

    // A class-31 object: its material name.
    private sealed record Material(string? Name);

    // Where a tab is stored: the parser of its stream, its object id and the position of its body there.
    internal readonly record struct StoredTab(Parser Owner, int Id, int Position);

    // A tab that was only checked, and its record count.
    private sealed record CheckedTab(StoredTab Tab, int Records);

    // The IdentityPart of a shared tab, kept in place of its CheckedTab so that the tab is decoded once.
    private sealed record IdentityTab(NwcPropertyTab? Part);

    internal sealed class Parser
    {
        private readonly LcObjectReader _reader;
        private readonly int _guidCount;
        private readonly int _maxExpandedPropertyReferences;
        private readonly SharedNodeTable? _sharedNodes;
        private bool _materializeProperties;

        // False when no occurrence will replay the checked tabs, so their stream positions are not kept.
        private readonly bool _keepStoredTabs;

        // Null in a parser of one LcOaPartitionProps stream, which holds roots and no nodes.
        private readonly Func<IReadOnlyList<byte[]>?>? _partitionProps;
        private readonly Func<int, object> _readBody;

        // The roots the null attribute slots take; ReadStream sets it from the header.
        private PartitionRoots? _roots;
        private enum Continuation { HierarchyTail, TopLevelNode, PartitionChild, ParentTrailer }
        private Continuation _continuation;

        public Parser(LcObjectReader reader, int guidCount, Func<IReadOnlyList<byte[]>?>? partitionProps,
            int maxExpandedPropertyReferences = DefaultMaxExpandedPropertyReferences, SharedNodeTable? sharedNodes = null,
            bool materializeProperties = true, bool keepStoredTabs = true)
        {
            _reader = reader;
            _guidCount = guidCount;
            _maxExpandedPropertyReferences = maxExpandedPropertyReferences;
            _sharedNodes = sharedNodes;
            _materializeProperties = materializeProperties;
            _keepStoredTabs = keepStoredTabs;
            _partitionProps = partitionProps;
            _readBody = ReadBody;
        }

        // [k][k root counts][100][n][n ptr][1], then the zero pad to 8. Older partition trees omit [k][root counts].
        public (Node[] Top, long Total) ReadStream(bool withoutPropertyCounts)
        {
            int k = withoutPropertyCounts ? 0 : _reader.ReadCount(4);
            var rootCounts = new int[k];
            for (int i = 0; i < k; i++)
            {
                rootCounts[i] = _reader.ReadCount(0);
            }

            _roots = new PartitionRoots(_reader, rootCounts, _partitionProps!, _materializeProperties);
            _reader.ReadImplicitRoot();
            var top = ReadNodes(_roots.TopClasses, "top-level node", topLevel: true);
            var (total, _, _) = Measure(top, 0);
            if (_reader.ReadInt32() != 1)
            {
                throw _reader.Fail("hierarchy tail is not 1");
            }

            _roots.End();
            _reader.ReadEnd();
            return (top, total);
        }

        // A LcOaPartitionProps root is always a new object (docs/format-notes.md §2.2.1).
        public object ReadPartitionRoot() => _reader.ReadPointer(PartitionRootClasses, _readBody, allowNull: false, allowBackReference: false)!;

        public void ReadEnd() => _reader.ReadEnd();

        /// <summary>The properties of a <see cref="StoredTab"/>, once the whole hierarchy is checked.</summary>
        public NwcPropertyTab ReadTab(StoredTab tab)
        {
            if (_reader.FindKept(tab.Id) is NwcPropertyTab shared)
            {
                return shared;
            }

            _materializeProperties = true;
            var read = (NwcPropertyTab)_reader.ReadAgain(tab.Id, tab.Position, _readBody);
            _reader.ReplaceKept(tab.Id, read);
            return read;
        }

        /// <summary>The records of a <see cref="StoredTab"/> that the IFC identities use, null without any. The decoded tab is not
        /// kept; a shared one keeps only this answer for its other slots.</summary>
        public NwcPropertyTab? ReadIdentityTab(StoredTab tab)
        {
            if (_reader.FindKept(tab.Id) is IdentityTab known)
            {
                return known.Part;
            }

            _materializeProperties = true;
            var part = IdentityPart((NwcPropertyTab)_reader.ReadAgain(tab.Id, tab.Position, _readBody));
            _reader.ReplaceKept(tab.Id, new IdentityTab(part));
            return part;
        }

        // In a tab body, before its first pointer.
        private StoredTab Here => new(this, _reader.Next - 1, _reader.Position);

        private object ReadBody(int classId) => classId switch
        {
            53 or 22 or 32 => ReadNode(classId),
            52 => ReadUsernameBody(),
            86 => ReadPropertyTab(),
            31 => ReadMaterial(),
            40 => ReadTransform(doubles: 3),
            41 => ReadTransform(doubles: 7),
            39 => ReadMatrix(),
            79 => ReadHyperlinks(),
            200 => ReadExtra(),
            182 => LegacyAppearanceAssetParser.ReadAsset(_reader, _readBody),
            183 => LegacyAppearanceAssetParser.ReadSchema(_reader, _readBody),
            185 => ReadMaterialJson(_reader),
            66 => ReadElementId(),
            70 => ReadStringProperty(),
            76 => ReadTextProperty(),
            92 => ReadPublishAttribute(),
            97 => ReadLegacyAppearance(),
            98 => ReadPlaneProperty(),
            180 => ReadClass180(),
            _ => throw new InvalidOperationException($"class {classId} has no body reader"),
        };

        private Node[] ReadNodes(ReadOnlySpan<int> allowedClasses, string slot, bool topLevel = false)
        {
            // A node pointer is never null, so it takes at least [1][id].
            int count = _reader.ReadCount(8);

            // Grown as items are read: an array sized from the count could take the rest of the stream at every nesting level.
            var nodes = new List<Node>();
            var enclosing = _continuation;
            for (int i = 0; i < count; i++)
            {
                _continuation = topLevel
                    ? (i + 1 < count ? Continuation.TopLevelNode : Continuation.HierarchyTail)
                    : (i + 1 < count ? Continuation.PartitionChild : Continuation.ParentTrailer);
                bool backReference = _reader.PeekInt32() == 1;
                var node = (Node)_reader.ReadPointer(allowedClasses, _readBody, allowNull: false, slot: slot)!;
                node.IsRepeated |= backReference;
                nodes.Add(node);
            }

            _continuation = enclosing;
            return [.. nodes];
        }

        // NODE53 / NODE22 (docs/format-notes.md §2.2): name, username, flags, X, Y attributes, and for 53 the children.
        // NODE32, a .nwd partition (docs/format-notes.md §2.2): one more string before the NODE53 body, then a trailer after its children.
        private Node ReadNode(int classId)
        {
            int nodeId = _reader.Next - 1;
            if (classId == 32)
            {
                // Empty in every file seen; the name that follows is the partition's source file name.
                _reader.ReadString();
            }

            string? name = _reader.ReadString();
            // Groups may omit the class-52 label; an omitted name also occurs on anonymous single-child wrappers.
            var username = (Username?)_reader.ReadPointer(UsernameClasses, _readBody,
                allowNull: classId == 53 && (name is null ? IsAnonymousWrapperAhead() : name.Length > 0), slot: classId switch
                {
                    32 => "class-32 node username",
                    53 => "class-53 node username",
                    _ => "class-22 node username",
                });
            bool hidden = (_reader.ReadInt32() & 1) != 0;
            int x = _reader.ReadInt32();
            if (x < 0 || x > _guidCount)
            {
                throw _reader.Fail($"element index {x} is outside the GUID table of {_guidCount}");
            }

            int attributeCount = _reader.ReadCount(4);
            List<NwcPropertyTab>? tabs = null;
            List<StoredTab>? storedTabs = null;
            List<NwcHyperlink>? hyperlinks = null;
            long ownProperties = 0;
            string? materialName = null;
            NwcTransform? transform = null;
            for (int i = 0; i < attributeCount; i++)
            {
                // A null slot takes the next LcOaPartitionProps root (docs/format-notes.md §2.2.1); a stored node is read once, so a shared one takes its roots once.
                switch (_reader.ReadPointer(AttributeClasses, _readBody) ?? _roots!.Take())
                {
                    case CheckedTab { Tab: var stored, Records: var count }:
                        if (_keepStoredTabs)
                        {
                            (storedTabs ??= []).Add(stored);
                        }

                        ownProperties = checked(ownProperties + count + 1);
                        break;
                    case NwcPropertyTab tab:
                        (tabs ??= []).Add(tab);

                        // An empty tab still costs a PropertyTabs entry in every occurrence.
                        ownProperties = checked(ownProperties + tab.Properties.Count + 1);
                        break;
                    case Material material:
                        materialName ??= material.Name ?? "";
                        break;
                    case NwcTransform xform:
                        transform ??= xform;
                        break;
                    case List<NwcHyperlink> { Count: > 0 } links:
                        (hyperlinks ??= []).AddRange(links);
                        break;
                }
            }

            Node[] children = classId switch
            {
                53 => ReadNodes(ChildClasses, "class-53 child"),
                32 => ReadNodes(PartitionChildClasses, "class-32 child"),
                _ => [],
            };
            if (classId == 32)
            {
                ReadPartitionTrailer(nodeId);
            }

            var (size, propertyReferences, height) = Measure(children, ownProperties);
            return new Node(classId, name ?? username?.Display ?? "", username?.Internal ?? "", x, hidden, materialName, transform, tabs, storedTabs?.ToArray(), hyperlinks, ownProperties, children, size, propertyReferences, height);
        }

        // Looks past a null username without consuming it: any flags, then X = 0, Y = 0 and one child.
        private bool IsAnonymousWrapperAhead()
        {
            var words = _reader.Remaining;
            return words.Length >= 20
                && words[8..16].IndexOfAnyExcept((byte)0) < 0
                && BinaryPrimitives.ReadInt32LittleEndian(words[16..]) == 1;
        }

        // The NODE32 trailer starts with its light objects, then holds the source file metadata (docs/format-notes.md §2.2).
        private void ReadPartitionTrailer(int partitionId)
        {
            if (_reader.ReadInt32() != 2)
            {
                throw _reader.Fail("partition trailer does not start with 2");
            }

            // A shared light takes only the two words of its back-reference.
            int lightCount = _reader.ReadCount(8);
            int light = 0;
            var start = _reader.Save();
            bool sharedFirst = false;
            bool retrying = false;
            bool useShared = false;
            int confirmed = 0;
            Func<int, object> readLight = classId =>
            {
                confirmed = light;
                bool hasFollowingLight = light + 1 < lightCount;
                return classId == 27 ? ReadPartitionLight(useShared, hasFollowingLight) : ReadLongPartitionLight(classId, useShared, hasFollowingLight);
            };

            // A plausible inline asset can consume several light references and still leave a
            // valid-looking next header. Keep the shared alternative until the entire list and
            // metadata fit. Retry iteratively so sibling lights never add to the call stack.
            Stack<(int Light, LcObjectReader.Checkpoint Start)>? alternatives = null;
            (int Light, InvalidDataException Error)? furthest = null;
            int slotsLeft = 2 * lightCount;
            while (true)
            {
                try
                {
                    for (; light < lightCount; light++)
                    {
                        slotsLeft--;
                        bool ambiguous = IsAmbiguousLight();
                        if (ambiguous && !retrying)
                        {
                            (alternatives ??= new()).Push((light, _reader.Save()));
                        }

                        useShared = ambiguous && (retrying ? !sharedFirst : sharedFirst);
                        retrying = false;
                        _reader.ReadPointer(PartitionLightClasses, readLight, allowNull: false, slot: "class-32 light");
                        // A shared candidate can skip arbitrary asset bytes as doubles. Reject
                        // a missing next pointer here, before counting another light attempt.
                        if (useShared && light + 1 < lightCount && !NextIsLight())
                        {
                            throw _reader.Fail("expected another partition light after a shared material index");
                        }
                        if (!useShared) confirmed = light + 1;
                    }

                    ReadPartitionMetadata(partitionId);
                    if (alternatives is not null && !AtPartitionEnd(partitionId))
                    {
                        throw _reader.Fail("expected the next node, parent trailer or hierarchy tail after partition metadata");
                    }
                    return;
                }
                catch (InvalidDataException error) when (alternatives is not null)
                {
                    // Keep the original inline diagnostic on a tie.
                    if (furthest is null || confirmed > furthest.Value.Light) furthest = (confirmed, error);
                    if (alternatives.Count == 0) throw furthest.Value.Error;
                    if (slotsLeft <= 0)
                    {
                        // An inline asset can absorb a whole sibling light. Give shared indices
                        // priority on one restart instead of exploring exponentially many prefixes.
                        if (sharedFirst) throw furthest.Value.Error;
                        sharedFirst = true;
                        slotsLeft = 2 * lightCount;
                        alternatives.Clear();
                        light = confirmed = 0;
                        _reader.Restore(start);
                        continue;
                    }

                    var retry = alternatives.Pop();
                    light = confirmed = retry.Light;
                    _reader.Restore(retry.Start);
                    retrying = true;
                }
            }
        }

        private bool IsAmbiguousLight()
        {
            // After [id, class, marker, index] the first aligned double can start with the word 182.
            int id = _reader.Next;
            return _sharedNodes is not null && _reader.Position % 8 == 0
                && (_reader.NextWordsAre([id, 27, 1, id + 1, 182])
                    || _reader.NextWordsAre([id, 28, 0, id + 1, 182]) || _reader.NextWordsAre([id, 28, 1, id + 1, 182])
                    || _reader.NextWordsAre([id, 29, 0, id + 1, 182]) || _reader.NextWordsAre([id, 29, 1, id + 1, 182]))
                && _sharedNodes.HasIndex(id + 1);
        }

        private bool AtPartitionEnd(int partitionId)
        {
            if (_continuation == Continuation.HierarchyTail) return _reader.NextInt32IsEnd(1);
            if (_continuation == Continuation.ParentTrailer) return NextIsPartitionTrailer();
            if (_reader.NextWordsAre([1, partitionId])) return true;
            foreach (int cls in _continuation == Continuation.PartitionChild ? PartitionChildClasses : _roots!.TopClasses)
            {
                if (_reader.NextIsPointer(cls)) return true;
            }
            return false;
        }

        // A trailer starts with 2, its light count and, for a positive count, a light pointer. The second word of a
        // full child trailer can also be 2, so the whole header is checked before the child's trailer counts as short.
        private bool NextIsPartitionTrailer()
        {
            if (!_reader.NextWordsAre([2])) return false;
            var start = _reader.Save();
            _reader.ReadInt32();
            bool trailer = _reader.ReadInt32() == 0 || NextIsLight();
            _reader.Restore(start);
            return trailer;
        }

        private void ReadPartitionMetadata(int partitionId)
        {
            SkipDoubles(3);
            _reader.ReadInt32();
            _reader.SkipString();
            _reader.ReadInt32();
            _reader.ReadInt32();
            _reader.ReadInt32();
            SkipDoubles(6);
            _reader.ReadInt32();
            _reader.SkipString();
            _reader.ReadInt32();
            _reader.SkipString();
            SkipDoubles(7);
            // A short DWG trailer ends with one zero word, even before its parent's trailer.
            int flags = _reader.ReadInt32();
            // A reference to this partition becomes valid when its body returns.
            if (flags == 0 && AtPartitionEnd(partitionId))
            {
                return;
            }
            _reader.ReadInt32();
        }

        private object ReadPartitionLight(bool useShared, bool hasFollowingLight)
        {
            if (_reader.ReadInt32() != 1)
            {
                throw _reader.Fail("class-27 light marker is not 1");
            }

            // A built-in light has a selector. A light with an asset has a class-182 or class-185 object in its place.
            bool hasAsset = _reader.PeekInt32() is not (-1 or 0 or 1);
            bool legacyAsset = hasAsset && !useShared && _reader.NextIsPointer(182);
            if (!hasAsset)
            {
                _reader.ReadInt32();
            }
            else if (legacyAsset || _sharedNodes?.TryReadMaterial(_reader, out _) != true)
            {
                ReadLightAsset(27);
            }

            // The thirteenth value is absent when the next light or the partition metadata starts in its place. A reference to
            // this same light is not taken as the next light here: its two words are read as the thirteenth value.
            SkipDoubles(12);
            if (!(hasFollowingLight ? NextIsLight() : NextIsPartitionMetadata()))
            {
                _reader.ReadDouble();
            }

            return Dropped;
        }

        // Classes 28 and 29: [i32 0 or 1][asset], then 16 or 17 doubles for class 28 and 21 or 22 for class 29. The record does
        // not store their count, so the light must end exactly where the next light or the partition metadata starts.
        private object ReadLongPartitionLight(int classId, bool useShared, bool hasFollowingLight)
        {
            int minValues = classId == 28 ? 16 : 21;
            int maxValues = minValues + 1;
            int id = _reader.Next - 1;
            if (_reader.ReadInt32() is not (0 or 1))
            {
                throw _reader.Fail($"class-{classId} light marker is not 0 or 1");
            }

            if ((!useShared && _reader.NextIsPointer(182)) || _sharedNodes?.TryReadMaterial(_reader, out _) != true)
            {
                ReadLightAsset(classId);
            }

            SkipDoubles(minValues);
            // The next slot can refer to this light, which is not finished yet, so NextIsLight does not see that reference.
            for (int count = minValues;
                !(hasFollowingLight ? NextIsLight() || _reader.NextWordsAre([1, id]) : NextIsPartitionMetadata());
                count++)
            {
                if (count == maxValues)
                {
                    throw _reader.Fail($"class-{classId} light does not end after {minValues} or {maxValues} values");
                }

                _reader.ReadDouble();
            }

            return Dropped;
        }

        private void ReadLightAsset(int classId) =>
            _reader.ReadPointer(NodeAssetClasses, _readBody, allowNull: false, allowBackReference: false, slot: $"class-{classId} asset");

        private bool NextIsLight() => _reader.NextIsPointer(27) || _reader.NextIsPointer(28) || _reader.NextIsPointer(29);


        // The partition metadata has three doubles and a word before its loader string. Nothing is consumed.
        private bool NextIsPartitionMetadata()
        {
            const int loaderOffset = 3 * sizeof(double) + sizeof(int);
            var remaining = _reader.Remaining;
            return remaining.Length >= loaderOffset && StartsWithLoaderName(remaining[loaderOffset..]);
        }

        private void SkipDoubles(int count)
        {
            for (int i = 0; i < count; i++)
            {
                _reader.ReadDouble();
            }
        }

        // Expanded size, property references and height of a node with these children; children finish before their parent, so theirs are known.
        private (long Size, long PropertyReferences, int Height) Measure(Node[] children, long ownProperties)
        {
            long size = 1;
            long propertyReferences = ownProperties;
            int height = 0;
            foreach (var child in children)
            {
                size = checked(size + child.Size);
                propertyReferences = checked(propertyReferences + child.PropertyReferences);
                height = Math.Max(height, child.Height);
            }

            height++;
            if (size > MaxExpandedNodes)
            {
                throw _reader.Fail($"expanded tree exceeds {MaxExpandedNodes} nodes");
            }

            // Each occurrence copies its node's tab references and records, so a small DAG over a property-heavy leaf multiplies them.
            if (propertyReferences > _maxExpandedPropertyReferences)
            {
                throw _reader.Fail($"expanded tree exceeds {_maxExpandedPropertyReferences} property references");
            }

            if (height > LcObjectReader.MaxNestingDepth)
            {
                throw _reader.Fail($"expanded tree exceeds {LcObjectReader.MaxNestingDepth} levels");
            }

            return (size, propertyReferences, height);
        }

        private Username ReadUsername(string? slot = null) =>
            (Username)_reader.ReadPointer(UsernameClasses, _readBody, allowNull: false, slot: slot)!;

        private Username ReadUsernameBody()
        {
            int id = _reader.Next - 1;
            string? display = _reader.ReadString();
            return new Username(id, display, _reader.ReadString());
        }

        // Class 86 (docs/format-notes.md §2.2): [str name][ptr username][i32 flags][i32 n] n x ([ptr key][i32 type][value]); one record per item.
        private object ReadPropertyTab()
        {
            var here = Here;
            string? name = ReadPropertyString();
            var username = ReadUsername("class-86 tab username");
            _reader.ReadInt32();
            string tab = name ?? username.Display ?? "";

            // An item is at least a back-referenced key and the type; the list grows as items are read, not from the count.
            int count = _reader.ReadCount(12);
            List<NwcPropertyRecord>? records = _materializeProperties ? [] : null;
            for (int i = 0; i < count; i++)
            {
                var key = ReadUsername("class-86 property key");
                int type = _reader.ReadInt32();
                string? value = ReadPropertyValue(type, out long? wideInteger);
                records?.Add(new NwcPropertyRecord
                {
                    FirstInt = key.Id,
                    Tag = 52,
                    Name = key.Display ?? "",
                    Class = tab,
                    ValueType = type,
                    Value = value,
                    IntValue = wideInteger,
                    TabInternalName = username.Internal,
                    InternalName = key.Internal,
                });
            }

            if (records is null) return new CheckedTab(here, count);
            return new NwcPropertyTab { Name = tab, InternalName = username.Internal, Properties = records };
        }

        // Both passes consume and validate the same value encoding; only the full tree needs formatted values.
        private string? ReadPropertyValue(int type, out long? wideInteger)
        {
            wideInteger = null;
            switch (type)
            {
                case 0:
                    return null;
                case 1 or 6 or 7 or 10 or 11:
                    double number = _reader.ReadDouble();
                    return _materializeProperties ? number.ToString(CultureInfo.InvariantCulture) : null;
                case 2 or 3:
                    int integer = _reader.ReadInt32();
                    return _materializeProperties ? integer.ToString(CultureInfo.InvariantCulture) : null;
                case 4 or 9:
                    return ReadPropertyString();
                case 5:
                    long seconds = _reader.ReadInt64();
                    return _materializeProperties ? FormatUnixSeconds(seconds) : null;
                case 8:
                    return ReadUsername("class-86 type-8 value").Display;
                case 12 or 13:
                    double x = _reader.ReadDouble(), y = _reader.ReadDouble();
                    if (type == 12)
                    {
                        double z = _reader.ReadDouble();
                        return _materializeProperties ? string.Create(CultureInfo.InvariantCulture, $"({x}, {y}, {z})") : null;
                    }

                    return _materializeProperties ? string.Create(CultureInfo.InvariantCulture, $"({x}, {y})") : null;
                case 15:
                    long value = _reader.ReadInt64();
                    wideInteger = value;
                    return _materializeProperties ? value.ToString(CultureInfo.InvariantCulture) : null;
                default:
                    throw _reader.Fail($"property value type {type} is unknown");
            }
        }

        // Only for strings whose contents and nullness are not needed for validation.
        private string? ReadPropertyString()
        {
            if (_materializeProperties) return _reader.ReadString();
            _reader.SkipString();
            return null;
        }

        // Class 66 (docs/format-notes.md §2.2.1): [str name = null][ptr 52 key][i32 flags] PAD8 [i64 value in 1..2^31-1],
        // a one-property tab named by its key.
        private object ReadElementId()
        {
            var here = Here;
            if (_reader.ReadString() is not null)
            {
                throw _reader.Fail("class-66 name is not null");
            }

            var key = ReadUsername("class-66 key");
            int flags = _reader.ReadInt32();
            bool dwgHandle = key.Internal == "LcOpDwgEntityAttrib";
            // MicroStation element ids use all 64 bits, so they can also be negative.
            bool wideKey = dwgHandle || key.Internal is "LcDgnElementId" or "LcDgnDMRSAttribute";
            bool legacyFlags = flags is 0x01000000 or 0x00020000;
            if (!legacyFlags && !(dwgHandle && flags is (0 or 0x02000000 or 0x03000000)))
            {
                throw _reader.Fail($"class-66 flags {flags:X8} are not 01000000 or 00020000");
            }

            long value = _reader.ReadInt64();
            bool fitsLegacyRange = value is >= 1 and <= int.MaxValue;
            if (!wideKey && !fitsLegacyRange)
            {
                throw _reader.Fail($"class-66 value {value} is outside 1..{int.MaxValue}");
            }

            if (!_materializeProperties) return new CheckedTab(here, 1);
            bool wide = !(legacyFlags && fitsLegacyRange);
            return SingleProperty(key, wide ? 15 : 2, value.ToString(CultureInfo.InvariantCulture), wide ? value : null);
        }

        // Class 70 stores a string value in the name field, followed by its key and flags.
        private object ReadStringProperty()
        {
            var here = Here;
            string? value = ReadPropertyString();
            var key = ReadUsername();
            _reader.ReadInt32();
            return _materializeProperties ? SingleProperty(key, 4, value) : new CheckedTab(here, 1);
        }

        // Class 76 keeps its optional label and its text value in separate strings.
        private object ReadTextProperty()
        {
            var here = Here;
            string? label = ReadPropertyString();
            var key = ReadUsername();
            _reader.ReadInt32();
            string? value = ReadPropertyString();
            return _materializeProperties ? SingleProperty(key, 4, value, label: label) : new CheckedTab(here, 1);
        }

        // Class 92 publish metadata has four strings on each side of the aligned timestamps.
        private object ReadPublishAttribute()
        {
            _reader.SkipString();
            _reader.ReadPointer(UsernameClasses, _readBody);
            _reader.ReadInt32();
            _reader.ReadInt32();
            for (int i = 0; i < 4; i++) _reader.SkipString();
            _reader.ReadInt64();
            _reader.ReadInt64();
            for (int i = 0; i < 4; i++) _reader.SkipString();
            return Dropped;
        }

        // Class 180: [str name][i32 0][i32 0][16 bytes], without alignment. The bytes have no known meaning, so they are dropped.
        private object ReadClass180()
        {
            _reader.SkipString();
            if (_reader.ReadInt32() != 0 || _reader.ReadInt32() != 0)
            {
                throw _reader.Fail("unsupported class-180 header");
            }

            for (int i = 0; i < 4; i++)
            {
                _reader.ReadInt32();
            }

            return Dropped;
        }

        // Legacy class 98: an unnamed attribute with one named group of vectors (8) and points (9).
        private object ReadPlaneProperty()
        {
            var here = Here;
            if (_reader.ReadString() is not null || !_reader.NextWordsAre([0, 0, 1]))
            {
                throw _reader.Fail("unsupported class-98 plane header");
            }

            _reader.ReadInt32();
            _reader.ReadInt32();
            _reader.ReadInt32();
            string tab = _reader.ReadString() ?? throw _reader.Fail("class-98 group name is null");
            int count = _reader.ReadCount(32);
            List<NwcPropertyRecord>? records = _materializeProperties ? [] : null;
            for (int i = 0; i < count; i++)
            {
                string name = _reader.ReadString() ?? throw _reader.Fail("class-98 field name is null");
                if (_reader.ReadInt32() is not (8 or 9))
                {
                    throw _reader.Fail("class-98 field is not a vector or point");
                }

                double x = _reader.ReadDouble(), y = _reader.ReadDouble(), z = _reader.ReadDouble();
                if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(z))
                {
                    throw _reader.Fail("class-98 coordinates are not finite");
                }

                records?.Add(new NwcPropertyRecord
                {
                    FirstInt = here.Id,
                    Tag = 98,
                    Name = name,
                    Class = tab,
                    ValueType = 12,
                    Value = string.Create(CultureInfo.InvariantCulture, $"({x}, {y}, {z})"),
                });
            }

            if (records is null) return new CheckedTab(here, count);
            return new NwcPropertyTab { Name = tab, Properties = records };
        }

        private static NwcPropertyTab SingleProperty(Username key, int valueType, string? value, long? intValue = null, string? label = null)
        {
            string name = label ?? key.Display ?? "";
            var record = new NwcPropertyRecord
            {
                FirstInt = key.Id,
                Tag = 52,
                Name = name,
                Class = name,
                ValueType = valueType,
                Value = value,
                IntValue = intValue,
                TabInternalName = key.Internal,
                InternalName = key.Internal,
            };
            return new NwcPropertyTab { Name = name, InternalName = key.Internal, Properties = [record] };
        }

        // The DWG form inserts a username and a zero word before its fourteen doubles.
        private Material ReadMaterial()
        {
            var material = new Material(_reader.ReadString());
            if (_reader.NextIsPointer(52))
            {
                ReadUsername();
                if (_reader.ReadInt32() != 0)
                {
                    throw _reader.Fail("class-31 material marker is not 0");
                }

                SkipDoubles(14);
            }
            else
            {
                SkipDoubles(15);
            }

            return material;
        }

        // Classes 40 and 41: [str name][i32 X or DWG username pointer][i32 flags], then the pose.
        private NwcTransform ReadTransform(int doubles)
        {
            string? name = _reader.ReadString();
            if (name is null && _reader.NextIsPointer(52))
            {
                ReadUsername();
            }
            else
            {
                _reader.ReadInt32();
            }

            _reader.ReadInt32();
            double tx = _reader.ReadDouble();
            double ty = _reader.ReadDouble();
            double tz = _reader.ReadDouble();

            Quaterniond rotation = Quaterniond.Identity;
            if (doubles == 7)
            {
                double qx = _reader.ReadDouble();
                double qy = _reader.ReadDouble();
                double qz = _reader.ReadDouble();
                double qw = _reader.ReadDouble();
                rotation = new Quaterniond(qx, qy, qz, qw).Normalized();
            }

            return new NwcTransform
            {
                Id = 0,
                Translation = new Vector3d(tx, ty, tz),
                Rotation = rotation,
                Scale = 1.0,
            };
        }

        // Class 39: [str name][i32 X or DWG username pointer][i32 flags][9 + 3 doubles][i32 reverses].
        private NwcTransform ReadMatrix()
        {
            string? name = _reader.ReadString();
            if (name is null && _reader.NextIsPointer(52))
            {
                ReadUsername();
            }
            else
            {
                _reader.ReadInt32();
            }

            _reader.ReadInt32();

            double m00 = _reader.ReadDouble();
            double m01 = _reader.ReadDouble();
            double m02 = _reader.ReadDouble();
            double m10 = _reader.ReadDouble();
            double m11 = _reader.ReadDouble();
            double m12 = _reader.ReadDouble();
            double m20 = _reader.ReadDouble();
            double m21 = _reader.ReadDouble();
            double m22 = _reader.ReadDouble();

            double tx = _reader.ReadDouble();
            double ty = _reader.ReadDouble();
            double tz = _reader.ReadDouble();

            int reverses = _reader.ReadInt32();

            double det = m00 * (m11 * m22 - m12 * m21)
                       - m01 * (m10 * m22 - m12 * m20)
                       + m02 * (m10 * m21 - m11 * m20);

            double len0 = Math.Sqrt(m00 * m00 + m01 * m01 + m02 * m02);
            double len1 = Math.Sqrt(m10 * m10 + m11 * m11 + m12 * m12);
            double len2 = Math.Sqrt(m20 * m20 + m21 * m21 + m22 * m22);
            double maxLen = Math.Max(len0, Math.Max(len1, len2));

            if (maxLen == 0.0)
            {
                return new NwcTransform
                {
                    Id = 0,
                    Translation = new Vector3d(tx, ty, tz),
                    Rotation = Quaterniond.Identity,
                    Scale = 0.0,
                    Matrix =
                    [
                        0.0, 0.0, 0.0, 0.0,
                        0.0, 0.0, 0.0, 0.0,
                        0.0, 0.0, 0.0, 0.0,
                        tx,  ty,  tz,  1.0,
                    ],
                };
            }

            double minLen = Math.Min(len0, Math.Min(len1, len2));
            bool uniformLengths = (maxLen - minLen) <= 1e-6 * maxLen;

            double dot01 = m00 * m10 + m01 * m11 + m02 * m12;
            double dot02 = m00 * m20 + m01 * m21 + m02 * m22;
            double dot12 = m10 * m20 + m11 * m21 + m12 * m22;
            double maxDot = Math.Max(Math.Abs(dot01), Math.Max(Math.Abs(dot02), Math.Abs(dot12)));
            bool orthogonal = maxDot <= 1e-5 * maxLen * maxLen;

            bool nonZeroDet = Math.Abs(det) > 0.0;

            if (uniformLengths && orthogonal && nonZeroDet)
            {
                double mag = (len0 + len1 + len2) / 3.0;
                double scale = (reverses != 0 || det < 0) ? -mag : mag;
                double invScale = 1.0 / scale;

                var rotation = Quaterniond.FromRotationMatrix(
                    m00 * invScale, m01 * invScale, m02 * invScale,
                    m10 * invScale, m11 * invScale, m12 * invScale,
                    m20 * invScale, m21 * invScale, m22 * invScale);

                return new NwcTransform
                {
                    Id = 0,
                    Translation = new Vector3d(tx, ty, tz),
                    Rotation = rotation,
                    Scale = scale,
                };
            }

            // General affine matrix (non-uniform scale, shear, or singular) that cannot be represented
            // by a uniform Scale + unit Quaternion. Store the exact 4x4 matrix.
            double[] fullMatrix =
            [
                m00, m01, m02, 0.0,
                m10, m11, m12, 0.0,
                m20, m21, m22, 0.0,
                tx,  ty,  tz,  1.0,
            ];

            return new NwcTransform
            {
                Id = 0,
                Translation = new Vector3d(tx, ty, tz),
                Rotation = Quaterniond.Identity,
                Scale = (reverses != 0 || det < 0) ? -1.0 : 1.0,
                Matrix = fullMatrix,
            };
        }

        // Class 79: [str][i32][i32][i32 n] n x ([str][str][ptr][i32 pts][3 pts f64]), no trailing int per item.
        private List<NwcHyperlink> ReadHyperlinks()
        {
            _reader.ReadString();
            _reader.ReadInt32();
            _reader.ReadInt32();
            int count = _reader.ReadCount(16);
            var list = new List<NwcHyperlink>(count);
            for (int i = 0; i < count; i++)
            {
                string name = _reader.ReadString() ?? string.Empty;
                string url = _reader.ReadString() ?? string.Empty;

                // In a LcOaPartitionProps root the item is class 52, so no node can start there (docs/format-notes.md §2.2.1). In the
                // hierarchy the item pointer's class family was not measured, so any class this parser knows, or null, is accepted.
                object? catObj = _reader.ReadPointer(_partitionProps is null ? UsernameClasses : KnownClasses, _readBody);
                string? category = catObj switch
                {
                    Username u => !string.IsNullOrEmpty(u.Display) ? u.Display : u.Internal,
                    _ => null,
                };
                int points = _reader.ReadCount(24);
                var link = new NwcHyperlink
                {
                    Name = name,
                    Url = url,
                    Category = category,
                };
                for (int p = 0; p < points; p++)
                {
                    double x = _reader.ReadDouble();
                    double y = _reader.ReadDouble();
                    double z = _reader.ReadDouble();
                    link.AttachmentPoints.Add(new Vector3d(x, y, z));
                }

                list.Add(link);
            }

            return list;
        }

        // Class 97 is a legacy appearance attribute with five counted lists of named groups.
        private object ReadLegacyAppearance()
        {
            _reader.ReadString();
            if (_reader.ReadInt32() != 0 || _reader.ReadInt32() != 0)
            {
                throw _reader.Fail("unsupported class-97 appearance header");
            }

            for (int list = 0; list < 5; list++)
            {
                int groups = _reader.ReadCount(8);
                for (int group = 0; group < groups; group++)
                {
                    _reader.ReadString();
                    int fields = _reader.ReadCount(12);
                    for (int field = 0; field < fields; field++)
                    {
                        _reader.ReadString();
                        int type = _reader.ReadInt32();
                        switch (type)
                        {
                            case 3: SkipDoubles(1); break;
                            case 7: SkipDoubles(3); break;
                            case 10: _reader.ReadString(); break;
                            default: throw _reader.Fail($"unsupported class-97 field type {type}");
                        }
                    }
                }
            }

            return Dropped;
        }

        // Class 200: [str name][i32 X][i32 Y] followed by an inline or shared asset, or a selector.
        private object ReadExtra()
        {
            _reader.ReadString();
            int x = _reader.ReadInt32();
            int y = _reader.ReadInt32();
            // The selector 1 can precede a zero or a new group pointer. Asset back-references use an earlier id.
            if (x == 0 && y == 0 && (_reader.PeekInt32() is -1 or 0
                || _reader.NextWordsAre([1, 0]) || _reader.NextWordsAre([1, _reader.Next, 53])))
            {
                _reader.ReadInt32();
            }
            else if (_reader.NextIsPointer(182) || _sharedNodes?.TryReadMaterial(_reader, out _) != true)
            {
                _reader.ReadPointer(NodeAssetClasses, _readBody, allowNull: false, slot: "class-200 asset");
            }

            return Dropped;
        }
    }

    // The LcOaPartitionProps roots (docs/format-notes.md §2.2.1), read on demand from the first null attribute slot:
    // the n-th null attribute slot of the hierarchy takes the n-th root of stream 0, then stream 1, and so on.
    private sealed class PartitionRoots
    {
        private readonly LcObjectReader _hierarchy;
        private readonly int[] _counts;
        private readonly Func<IReadOnlyList<byte[]>?> _source;
        private readonly bool _materializeProperties;
        private IReadOnlyList<byte[]> _streams = [];
        private long _unread;
        private bool _checked;
        private int _slots;

        // The current stream, the roots read from it and its parser; the streams before it are read and ended.
        private int _stream;
        private int _taken;
        private Parser? _current;

        public PartitionRoots(LcObjectReader hierarchy, int[] counts, Func<IReadOnlyList<byte[]>?> source, bool materializeProperties)
        {
            _hierarchy = hierarchy;
            _counts = counts;
            _source = source;
            _materializeProperties = materializeProperties;
            _unread = counts.Sum(c => (long)c);
        }

        public ReadOnlySpan<int> TopClasses => _counts.Length == 0 ? TopLevelClassesWithoutPropertyStreams : TopLevelClasses;

        /// <summary>The root of the next null attribute slot.</summary>
        public object Take()
        {
            Check();
            _slots++;
            if (_stream == _streams.Count)
            {
                throw _hierarchy.Fail($"null attribute slot {_slots} has no {PropsSegment} root");
            }

            object root = Current().ReadPartitionRoot();
            _taken++;
            _unread--;
            EndReadStreams();
            return root;
        }

        /// <summary>After the hierarchy tail: every root filled a slot. Each stream was ended after its last root, or when passed.</summary>
        public void End()
        {
            Check();
            if (_unread > 0)
            {
                throw _hierarchy.Fail($"{_unread} {PropsSegment} roots fill no null attribute slot");
            }
        }

        private void Check()
        {
            if (_checked)
            {
                return;
            }

            _checked = true;
            var streams = _source();
            if (streams is null)
            {
                if (_unread > 0)
                {
                    throw _hierarchy.Fail($"the header names {_unread} {PropsSegment} roots, but the file has no {PropsSegment} segment");
                }

                return;
            }

            if (streams.Count != _counts.Length)
            {
                throw new InvalidDataException($"{PropsSegment}: {streams.Count} root streams, but the hierarchy header names {_counts.Length}");
            }

            _streams = streams;
            EndReadStreams();
        }

        // Ends the current stream while all its roots are read, so a stream with no roots is ended when passed.
        private void EndReadStreams()
        {
            while (_stream < _streams.Count && _taken == _counts[_stream])
            {
                Current().ReadEnd();
                _stream++;
                _taken = 0;
                _current = null;
            }
        }

        private Parser Current() => _current ??= new Parser(CreateReader(_streams[_stream], $"{PropsSegment} stream {_stream}", _materializeProperties),
            0, null, materializeProperties: _materializeProperties);
    }
}
