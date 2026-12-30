using System.Buffers.Binary;
using NwcIO.Model;
using Xunit;

namespace NwcIO.Tests;

public class NodeOccurrenceTests
{
    private sealed record Copy(int Id, int? Parent, int? Element, string Name, string Class, int Tag, bool Hidden, bool IsElement,
        bool IsLinkPlacement, Guid? Guid, string? Ifc, string? SourceIfc, NwcPropertyTab[] Tabs, NwcHyperlink[] Links);

    private static Copy CopyOf(NwcNodeOccurrence o) => new(o.Id, o.ParentId, o.ElementId, o.Name, o.Class, o.Tag, o.IsHidden, o.IsElement,
        o.IsLinkPlacement, o.ElementGuid, o.IfcGlobalId, o.SourceIfcGlobalId, [.. o.PropertyTabs], [.. o.Hyperlinks]);

    private static List<NwcNode> Preorder(NwcNode root)
    {
        var nodes = new List<NwcNode>();
        void Add(NwcNode node)
        {
            nodes.Add(node);
            node.Children.ForEach(Add);
        }

        Add(root);
        return nodes;
    }

    private static readonly NwcReaderOptions TreeOnly = new() { ReadMeshes = false };

    private static NwcDocument Open(byte[] bytes, NwcReaderOptions options)
    {
        using var input = new MemoryStream(bytes);
        return NwcDocument.Open(input, options);
    }

    // A shared subtree, inline and partition properties, a repeated tab, hyperlinks, a sibling pair of one element, an element
    // placed again under another parent, and both sources of IFC ids.
    private static byte[] Model(byte[]? visibility = null)
    {
        var common = new Tab("Common", "Common", "common", new Prop("Mark", "mark", 4, "M"), new Prop("Count", "count", 2, 7));
        var ifc = new Tab("Element", "Element", "LcRevitData_Element",
            new Prop("IfcGUID", "lcldrevit_parameter_-1019000", 4, "0123456789ABCDEFGHIJKL"));
        var source = new Tab("Element", "Element", "lcatfconsumer_Element_tab",
            new Prop("GlobalId", "lcatfconsumer_parameter_GlobalId", 4, "1123456789ABCDEFGHIJKL"));
        var body = new TreeNode("Body", "Solid", Slots: [new HTab(common), new PId(42), new P79()]);
        var element = new TreeNode("Wall", "LcRevitInstance", X: 1, Slots: [new HTab(ifc), new HTab(common)], Children: [body]);
        var pair = new TreeNode("Wall", "Solid", X: 1);
        var shared = new TreeNode("Linked", "Group", Children: [element, new TreeNode("Door", "LcRevitInstance", X: 2)]);
        var (hierarchy, props) = SyntheticTree.Write(2,
            new("Level", "Group", Slots: [new PTab(common), new HTab(source)], Children: [element, pair, body]),
            new("Host", "Group", Children: [shared]),
            shared);
        BinaryPrimitives.WriteInt32LittleEndian(hierarchy.AsSpan(HiddenFlagOffset(hierarchy)), 1);
        var guids = new byte[8 + 32];
        guids[0] = 1;
        guids[4] = 2;
        Guid.Parse("11111111-2222-3333-4444-555555555555").TryWriteBytes(guids.AsSpan(8));
        Guid.Parse("66666666-7777-8888-9999-aaaaaaaaaaaa").TryWriteBytes(guids.AsSpan(24));
        return SyntheticNwcFile.Build(hierarchy, null, [], [], partitionProps: props,
            extraStreams: visibility is null ? [("LcOpGuidStore", guids)] : [("LcOpGuidStore", guids), ("LcOpShadOverridesElement", visibility)]);
    }

    // An ordinary read applies the document's visibility overrides to the tree it builds.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Open_AppliesDocumentVisibilityLikeAnOrdinaryRead(bool asynchronous)
    {
        var plain = Preorder(Open(Model(), TreeOnly).RootNode!);
        var host = plain.Single(n => n.Name == "Host");
        var door = plain.Last(n => n.Name == "Door");
        Assert.True(host.IsHidden);
        Assert.False(door.IsHidden);
        Assert.True(plain.Count(n => n.Name == "Door") > 1);

        // Show the hidden group and hide one occurrence of a repeated node.
        byte[] bytes = Model(new LcGraphWriter().Int(2).Int(host.Id).Int(0x001).Int(door.Id).Int(0x101).Int(0).ToArray());
        var expected = Preorder(Open(bytes, TreeOnly).RootNode!).Select(n => n.IsHidden).ToList();
        Assert.False(expected[host.Id]);
        Assert.True(expected[door.Id]);

        var hidden = new List<bool>();
        var options = new NwcReaderOptions { ReadMeshes = false, OnNodeOccurrence = o => hidden.Add(o.IsHidden) };
        using var input = new MemoryStream(bytes);
        var document = asynchronous ? await NwcDocument.OpenAsync(input, options) : NwcDocument.Open(input, options);

        Assert.Equal(expected, hidden);
        Assert.DoesNotContain(document.Diagnostics, d => d.Code == "document-visibility-unreadable");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Open_UnreadableDocumentVisibilityWarnsLikeAnOrdinaryRead(bool missingNode)
    {
        // Either the first id past the tree, or a trailer that is not 0. Neither applies the readable override of node 1.
        int node = missingNode ? Preorder(Open(Model(), TreeOnly).RootNode!).Count : 2;
        byte[] bytes = Model(new LcGraphWriter().Int(2).Int(1).Int(0x101).Int(node).Int(0x101).Int(missingNode ? 0 : 1).ToArray());
        var ordinary = Open(bytes, TreeOnly);
        var hidden = new List<bool>();
        var document = Open(bytes, new() { ReadMeshes = false, OnNodeOccurrence = o => hidden.Add(o.IsHidden) });

        var expected = Assert.Single(ordinary.Diagnostics, d => d.Code == "document-visibility-unreadable");
        var warning = Assert.Single(document.Diagnostics, d => d.Code == "document-visibility-unreadable");
        Assert.Equal((expected.Severity, expected.Message), (warning.Severity, warning.Message));
        Assert.Equal(Preorder(ordinary.RootNode!).Select(n => n.IsHidden), hidden);
    }

    // The flags word of the "Host" group: it follows the class name of its username, a unique "Host" + "Group" pair.
    private static int HiddenFlagOffset(byte[] hierarchy)
    {
        int name = hierarchy.AsSpan().LastIndexOf("Host"u8);
        int cls = name + hierarchy.AsSpan(name).IndexOf("Group"u8);
        return (cls + 5 + 3) & ~3;
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task Open_DeliversTheNodesOfAnOrdinaryReadInPreorder(bool asynchronous, bool properties)
    {
        byte[] bytes = Model();
        using var reference = new MemoryStream(bytes);
        var expected = Preorder(NwcDocument.Open(reference, new() { ReadMeshes = false, ReadPropertyRecords = properties }).RootNode!);
        var copies = new List<Copy>();
        var options = new NwcReaderOptions
        {
            ReadMeshes = false,
            ReadPropertyRecords = properties,
            KeepStreamCatalog = false,
            OnNodeOccurrence = o => copies.Add(CopyOf(o)),
        };
        using var input = new MemoryStream(bytes);
        var document = asynchronous ? await NwcDocument.OpenAsync(input, options) : NwcDocument.Open(input, options);

        // The model has every case the comparison is meant to cover.
        Assert.Contains(expected, n => n.IsHidden);
        Assert.Contains(expected, n => n.IsLinkPlacement);
        Assert.Contains(expected, n => n.Element is not null && !n.IsElement && !n.IsLinkPlacement && n.Tag == 22 && n.Name == "Wall");
        Assert.Contains(expected, n => n.IfcGlobalId == "0123456789ABCDEFGHIJKL");
        Assert.Contains(expected, n => n.SourceIfcGlobalId == "1123456789ABCDEFGHIJKL");
        Assert.Equal(properties, expected.Exists(n => n.Hyperlinks.Count > 0));
        Assert.Equal(properties, expected.Exists(n => n.PropertyTabs.Count > 1));

        Assert.Null(document.RootNode);
        Assert.Equal(expected.Count, copies.Count);
        for (int i = 0; i < copies.Count; i++)
        {
            var (node, copy) = (expected[i], copies[i]);
            Assert.Equal((i, node.Parent?.Id, node.Element?.Id), (copy.Id, copy.Parent, copy.Element));
            Assert.Equal((node.Name, node.Class, node.Tag, node.IsHidden), (copy.Name, copy.Class, copy.Tag, copy.Hidden));
            Assert.Equal((node.IsElement, node.IsLinkPlacement), (copy.IsElement, copy.IsLinkPlacement));
            Assert.Equal((node.ElementGuid, node.IfcGlobalId, node.SourceIfcGlobalId), (copy.Guid, copy.Ifc, copy.SourceIfc));
            Assert.Equal(node.PropertyTabs.Select(t => (t.Name, t.InternalName)), copy.Tabs.Select(t => (t.Name, t.InternalName)));
            AssertSameProperties(node, copy.Tabs);
            Assert.Equal(node.Hyperlinks.Select(h => h.ToString()), copy.Links.Select(h => h.ToString()));
        }
    }

    private static void AssertSameProperties(NwcNode node, NwcPropertyTab[] tabs) => Assert.Equal(
        node.Properties.Select(p => (p.FirstInt, p.Tag, p.Name, p.InternalName, p.Class, p.TabInternalName, (p.ValueType, p.Value, p.IntValue))),
        tabs.SelectMany(t => t.Properties).Select(p => (p.FirstInt, p.Tag, p.Name, p.InternalName, p.Class, p.TabInternalName, (p.ValueType, p.Value, p.IntValue))));

    // Every attribute class that gives a tab, with new and back-referenced names, and a tab of the hierarchy placed by reference.
    [Fact]
    public void Open_DeliversTabsOfEveryClassWithSharedNames()
    {
        var hierarchy = HierarchyParserTests.Begin(roots: [6]);
        HierarchyParserTests.Group(hierarchy, 2);
        int tab = 0;
        HierarchyParserTests.Leaf(hierarchy, 2, w =>
        {
            tab = w.New(86);
            w.Str(null);
            int name = HierarchyParserTests.Username(w, "Tab", "lcTab");
            w.Int(0).Int(3);
            int key = HierarchyParserTests.Username(w, "Key", "lcKey");
            w.Int(4).Str("text");
            w.Ref(key).Int(8);
            HierarchyParserTests.Username(w, "Value", null);
            w.Ref(name).Int(8).Ref(key);
            w.Null();
        });
        HierarchyParserTests.Leaf(hierarchy, 6, w => w.Ref(tab).Null().Null().Null().Null().Null());

        var props = new LcGraphWriter();
        props.New(86);
        props.Str("First");
        int shared = HierarchyParserTests.Username(props, "Shared", "lcShared");
        props.Int(0).Int(2);
        props.Ref(shared).Int(15).Long(-5);
        HierarchyParserTests.Username(props, "Other", "lcOther");
        props.Int(5).Long(1_700_000_000);
        props.New(66);
        props.Str(null).Ref(shared).Int(0x01000000).Long(42);
        props.New(70);
        props.Str("string value").Ref(shared).Int(0);
        props.New(76);
        props.Str("Label").Ref(shared).Int(0).Str("text value");
        props.New(98);
        props.Str(null).Int(0).Int(0).Int(1).Str("Plane").Int(1).Str("Normal").Int(8).Double(0).Double(0).Double(1);
        props.New(86);
        props.Str("Last").Ref(shared).Int(0).Int(0);

        byte[] bytes = SyntheticNwcFile.Build(HierarchyParserTests.End(hierarchy), null, [], [], partitionProps: [props.ToArray()]);
        var expected = Preorder(Open(bytes, TreeOnly).RootNode!);
        var copies = new List<Copy>();
        Open(bytes, new() { ReadMeshes = false, OnNodeOccurrence = o => copies.Add(CopyOf(o)) });

        Assert.Equal([0, 0, 2, 6], expected.Select(n => n.PropertyTabs.Count));
        Assert.Equal(["string value", "text value"], expected[3].Properties.Where(p => p.ValueType == 4 && p.Value != "text").Select(p => p.Value));
        Assert.Equal(expected.Count, copies.Count);
        for (int i = 0; i < copies.Count; i++)
        {
            Assert.Equal(expected[i].PropertyTabs.Select(t => (t.Name, t.InternalName, t.Properties.Count)),
                copies[i].Tabs.Select(t => (t.Name, t.InternalName, t.Properties.Count)));
            AssertSameProperties(expected[i], copies[i].Tabs);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Open_ReleasesTheTabsOfDeliveredNodes(bool partition)
    {
        const int Count = 20_000;
        var (hierarchy, props) = SyntheticTree.Write(1, new TreeNode("Group", "Group", Children: [.. Enumerable.Range(0, Count).Select(i =>
        {
            var tab = new Tab("T", "T", "t", new Prop("P", "p", 2, i));
            return new TreeNode("Leaf", "Solid", Slots: [partition ? new PTab(tab) : new HTab(tab)]);
        })]));
        var delivered = new List<WeakReference>(Count);
        int alive = -1;
        Open(SyntheticNwcFile.Build(hierarchy, null, [], [], partitionProps: partition ? props : null), new()
        {
            ReadMeshes = false,
            OnNodeOccurrence = o =>
            {
                if (o.Tag != 22) return;
                delivered.Add(new WeakReference(o.PropertyTabs[0]));
                if (delivered.Count < Count) return;
                GC.Collect();
                alive = delivered.Count(t => t.IsAlive);
            },
        });

        Assert.InRange(alive, 0, Count / 10);
    }

    [Fact]
    public void Open_DeliversTheTransformOfANode()
    {
        var hierarchy = HierarchyParserTests.TransformLeafHierarchy();
        byte[] bytes = SyntheticNwcFile.Build(hierarchy, null, [], []);
        var expected = Open(bytes, TreeOnly).RootNode!.Children[0].Children[0].Transform!;
        var transforms = new List<NwcTransform?>();
        Open(bytes, new() { ReadMeshes = false, OnNodeOccurrence = o => transforms.Add(o.Transform) });

        Assert.Equal([null, null, expected.Translation], transforms.Select(t => t?.Translation));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Open_DeliversOccurrencesAfterThePlacementsWithTheSameLeafIds(bool borrowed)
    {
        var events = new List<(string Kind, int Id, int Tag)>();
        using var input = new MemoryStream(SyntheticNwcFile.Build(FormatVectors.H1, FormatVectors.F1, [FormatVectors.R1], [120]));
        var document = NwcDocument.Open(input, new()
        {
            KeepStreamCatalog = false,
            OnMeshPlacement = borrowed ? null : (leaf, _, _) => events.Add(("mesh", leaf, 0)),
            OnBorrowedMeshPlacement = borrowed ? (leaf, _, _) => events.Add(("mesh", leaf, 0)) : null,
            OnNodeOccurrence = o => events.Add(("node", o.Id, o.Tag)),
        });

        int meshes = events.FindIndex(e => e.Kind == "node");
        Assert.True(meshes > 0);
        Assert.All(events.Skip(meshes), e => Assert.Equal("node", e.Kind));
        Assert.Equal(Enumerable.Range(0, 8), events.Skip(meshes).Select(e => e.Id));
        Assert.All(events.Take(meshes), e => Assert.Equal(22, events[meshes + e.Id].Tag));
        Assert.Null(document.RootNode);
        Assert.Empty(document.Meshes);
    }

    [Fact]
    public void Open_WithoutMeshesStillChecksLinksAndKeepsTransforms()
    {
        byte[] bytes = SyntheticNwcFile.Build(FormatVectors.H1, FormatVectors.F1, [FormatVectors.R1], [120]);
        var expected = Open(bytes, TreeOnly);
        int calls = 0;
        var document = Open(bytes, new() { ReadMeshes = false, OnNodeOccurrence = _ => calls++ });
        Assert.Equal(8, calls);
        Assert.NotEmpty(expected.Transforms);
        Assert.Equal(expected.Transforms.Select(t => (t.Id, t.Translation)), document.Transforms.Select(t => (t.Id, t.Translation)));

        // Node 1 is a group, so a fragment must not point to it.
        byte[] invalid = SyntheticNwcFile.Build(FormatVectors.H1,
            SyntheticFragments.Build(new Frag(1, Vector3d.Zero, -1, 2, 4, Rec: 1)), [FormatVectors.R1], [120]);
        var ordinary = Assert.Throws<InvalidDataException>(() => Open(invalid, TreeOnly));
        var error = Assert.Throws<InvalidDataException>(() => Open(invalid,
            new() { ReadMeshes = false, OnNodeOccurrence = _ => Assert.Fail("Invalid input was emitted") }));
        Assert.Equal(ordinary.Message, error.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Open_RepeatedOccurrencesAllocateNothingPerNode(bool readProperties)
    {
        const int Count = 16_384;
        var tab = new Tab("T", "T", "t", [.. Enumerable.Range(0, 24).Select(i => new Prop($"P{i}", $"p{i}", 4, "value"))]);
        var leaf = new TreeNode("Leaf", "Solid", Slots: [new HTab(tab)]);
        var (hierarchy, _) = SyntheticTree.Write(1, new TreeNode("Group", "Group", Children: [.. Enumerable.Repeat(leaf, Count)]));
        long first = 0, last = 0;
        int calls = 0, properties = 0;
        Open(SyntheticNwcFile.Build(hierarchy, null, [], []), new()
        {
            ReadMeshes = false,
            ReadPropertyRecords = readProperties,
            OnNodeOccurrence = o =>
            {
                if (o.Tag != 22) return;
                properties += o.PropertyTabs.Count == 0 ? 0 : o.PropertyTabs[0].Properties.Count;
                properties += o.Hyperlinks.Count;
                last = GC.GetAllocatedBytesForCurrentThread();
                if (calls++ == 0) first = last;
            },
        });

        Assert.Equal((Count, readProperties ? 24 * Count : 0), (calls, properties));
        Assert.True(last - first < Count, $"{last - first} bytes allocated between the first and last leaf");
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task Open_CanStreamPartitionPropertiesWithoutKeepingFlatRecords(bool asynchronous, bool readProperties)
    {
        const int Leaves = 32;
        var values = Enumerable.Range(0, Leaves).Select(i => new string((char)('A' + i), 32_768)).ToArray();
        var (hierarchy, props) = SyntheticTree.Write(2, new TreeNode("Group", "Group", Children: [.. values.Select(value =>
            new TreeNode("Leaf", "Solid", Slots: [new PTab(new Tab("Item", "Item", "item", new Prop("Note", "note", 4, value)))]))]));
        byte[] bytes = SyntheticNwcFile.Build(hierarchy, null, [], [], partitionProps: props);
        var ordinary = Open(bytes, new() { ReadMeshes = false, KeepStreamCatalog = false });
        Assert.Equal(values, ordinary.PropertyRecords.Where(p => p.Name == "Note").Select(p => p.Value));

        int leaves = 0;
        var options = new NwcReaderOptions
        {
            ReadMeshes = false,
            ReadPropertyRecords = readProperties,
            ReadFlatPropertyRecords = false,
            KeepStreamCatalog = false,
            OnNodeOccurrence = node =>
            {
                if (node.Tag != 22) return;
                if (readProperties)
                    Assert.Equal(values[leaves], Assert.Single(Assert.Single(node.PropertyTabs).Properties).Value);
                else
                    Assert.Empty(node.PropertyTabs);
                leaves++;
            },
        };
        using var input = new MemoryStream(bytes);
        var document = asynchronous ? await NwcDocument.OpenAsync(input, options) : NwcDocument.Open(input, options);

        Assert.Equal(Leaves, leaves);
        Assert.Null(document.RootNode);
        Assert.Empty(document.PropertyRecords);
    }

    [Fact]
    public void Open_SkippingDbCacheFlatRecordsKeepsTheWriterTreeAndItsProperties()
    {
        var root = new NwcNode { Id = 0, Name = "Root", Class = "Model" };
        root.Properties.Add(new NwcPropertyRecord { FirstInt = 1, Tag = 52, Name = "Note", Class = "Item", ValueType = 4, Value = "text" });
        byte[] bytes = NwcDocument.Create(rootNode: root).ToByteArray();
        var document = Open(bytes, new() { ReadFlatPropertyRecords = false, OnNodeOccurrence = _ => Assert.Fail("No indexed tree") });

        Assert.Contains(document.PropertyRecords, p => p.Name == "Note" && p.Value == "text");
        Assert.Equal("text", Assert.Single(document.RootNode!.Properties, p => p.Name == "Note").Value);
    }

    [Fact]
    public void Open_RepeatedSubtreesReadTheirPropertiesOnce()
    {
        const int Leaves = 1_000;
        var subtree = new TreeNode("Model", "Group", Children: [.. Enumerable.Range(0, Leaves).Select(i =>
            new TreeNode("Leaf", "Solid", Slots: [new HTab(new Tab("T", "T", "t", [.. Enumerable.Repeat(new Prop("P", "p", 2, i), 4)]))]))]);
        var (hierarchy, _) = SyntheticTree.Write(1, new TreeNode("Host", "Group", Children: [subtree, subtree, subtree]));
        var delivered = new List<NwcPropertyTab>();
        Open(SyntheticNwcFile.Build(hierarchy, null, [], []), new()
        {
            ReadMeshes = false,
            OnNodeOccurrence = o => delivered.AddRange(o.PropertyTabs),
        });

        Assert.Equal(3 * Leaves, delivered.Count);
        Assert.Equal(Leaves, delivered.Distinct(ReferenceEqualityComparer.Instance).Count());
    }

    // One tab in many slots is read once and delivered as one instance, in the hierarchy and below a repeated group.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void Open_ATabSharedByNodesIsOneInstance(int placements)
    {
        var tab = new HTab(new Tab("T", "T", "t", new Prop("P", "p", 4, "value")));
        var group = new TreeNode("Model", "Group", Children: [.. Enumerable.Range(0, 100).Select(_ => new TreeNode("Leaf", "Solid", Slots: [tab, tab]))]);
        var (hierarchy, _) = SyntheticTree.Write(1, new TreeNode("Host", "Group", Children: [.. Enumerable.Repeat(group, placements)]));
        var delivered = new List<NwcPropertyTab>();
        Open(SyntheticNwcFile.Build(hierarchy, null, [], []), new()
        {
            ReadMeshes = false,
            OnNodeOccurrence = o => delivered.AddRange(o.PropertyTabs),
        });

        Assert.Equal(200 * placements, delivered.Count);
        Assert.Equal("value", Assert.Single(delivered.Distinct(ReferenceEqualityComparer.Instance).Cast<NwcPropertyTab>()).Properties[0].Value);
    }

    // A hyperlink category can be any known object, so a node can be read while its owner's slots are still being read.
    [Fact]
    public void Open_ANodeInsideAHyperlinkLeavesTheTabsOfItsOwner()
    {
        var hierarchy = HierarchyParserTests.Begin();
        HierarchyParserTests.Group(hierarchy, 1);
        HierarchyParserTests.Leaf(hierarchy, 3, w =>
        {
            HierarchyParserTests.PropertyTab(w, 2);
            w.New(79);
            w.Str(null).Int(0).Int(0).Int(1).Str("a").Str("b");
            HierarchyParserTests.Leaf(w, 1, inner => HierarchyParserTests.PropertyTab(inner, 1));
            w.Int(0);
            HierarchyParserTests.PropertyTab(w, 3);
        });
        byte[] bytes = SyntheticNwcFile.Build(HierarchyParserTests.End(hierarchy), null, [], []);
        var expected = Preorder(Open(bytes, TreeOnly).RootNode!);
        var counts = new List<int[]>();
        Open(bytes, new() { ReadMeshes = false, OnNodeOccurrence = o => counts.Add([.. o.PropertyTabs.Select(t => t.Properties.Count)]) });

        Assert.Equal([2, 3], expected[2].PropertyTabs.Select(t => t.Properties.Count));
        Assert.Equal(expected.Select(n => n.PropertyTabs.Select(t => t.Properties.Count).ToArray()), counts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Open_InvalidHierarchyFailsLikeAnOrdinaryReadBeforeTheFirstCallback(bool overLimit)
    {
        var (hierarchy, _) = SyntheticTree.Write(1, new TreeNode("Group", "Group", Slots:
            [new HTab(new Tab("T", "T", "t", new Prop("P", "p", 2, 1)))], Children: [new("Leaf", "Solid")]));
        if (!overLimit)
        {
            hierarchy[Array.LastIndexOf(hierarchy, (byte)1)] = 2; // the hierarchy tail, read after every node
        }

        byte[] bytes = SyntheticNwcFile.Build(hierarchy, null, [], []);
        int limit = overLimit ? 1 : 100;
        var ordinary = Assert.Throws<InvalidDataException>(() => Open(bytes,
            new() { ReadMeshes = false, MaxExpandedPropertyReferences = limit }));
        var error = Assert.Throws<InvalidDataException>(() => Open(bytes, new()
        {
            ReadMeshes = false,
            MaxExpandedPropertyReferences = limit,
            OnNodeOccurrence = _ => Assert.Fail("Invalid input was emitted"),
        }));
        Assert.Contains(overLimit ? "property references" : "tail is not 1", error.Message);
        Assert.Equal(ordinary.Message, error.Message);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(8)]
    public async Task OpenAsync_CancellationFromACallbackAbortsTheOpen(int cancelAt)
    {
        using var input = new MemoryStream(SyntheticNwcFile.Build(FormatVectors.H1, null, [], []));
        using var source = new CancellationTokenSource();
        int calls = 0;
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => NwcDocument.OpenAsync(input, new()
        {
            ReadMeshes = false,
            OnNodeOccurrence = _ => { if (++calls == cancelAt) source.Cancel(); },
        }, cancellationToken: source.Token));
        Assert.Equal(source.Token, error.CancellationToken);
        Assert.Equal(cancelAt, calls);
    }

    [Fact]
    public void Open_PropagatesConsumerFailures()
    {
        using var input = new MemoryStream(SyntheticNwcFile.Build(FormatVectors.H1, null, [], []));
        var failure = new InvalidOperationException("Consumer failed");
        var error = Assert.Throws<InvalidOperationException>(() => NwcDocument.Open(input,
            new() { ReadMeshes = false, OnNodeOccurrence = _ => throw failure }));
        Assert.Same(failure, error);
    }

    [Fact]
    public async Task Open_StoredMeshesWithoutATreeAreRejected()
    {
        byte[] bytes = SyntheticNwcFile.Build(FormatVectors.H1, FormatVectors.F1, [FormatVectors.R1], [120]);
        var options = new NwcReaderOptions { OnNodeOccurrence = _ => Assert.Fail("Unexpected callback") };
        using var input = new MemoryStream(bytes);
        Assert.Contains("ReadMeshes", Assert.Throws<ArgumentException>(() => NwcDocument.Open(input, options)).Message);
        using var asyncInput = new MemoryStream(bytes);
        await Assert.ThrowsAsync<ArgumentException>(() => NwcDocument.OpenAsync(asyncInput, options));
    }

    // Without fragments no geometry record is placed, so there is no stored mesh to refer to the tree.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Open_GeometryWithoutFragmentsDeliversTheNodes(bool placementHandler)
    {
        byte[] bytes = SyntheticNwcFile.Build(FormatVectors.H1, null, [FormatVectors.R1], [120]);
        var ids = new List<int>();
        var document = Open(bytes, new()
        {
            OnMeshPlacement = placementHandler ? (_, _, _) => Assert.Fail("No fragment places the geometry") : null,
            OnNodeOccurrence = o => ids.Add(o.Id),
        });

        Assert.Equal(Enumerable.Range(0, 8), ids);
        Assert.Null(document.RootNode);
        Assert.Empty(document.Meshes);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Open_FragmentsWithoutRetainedMeshesDeliverTheNodes(bool asynchronous, bool pointCloud)
    {
        byte[] cloud = new LcGraphWriter().Int(100).Int(181).ToArray();
        byte[] fragments = pointCloud ? SyntheticFragments.Build(new Frag(2, Vector3d.Zero, 1, 9, 27, Rec: 2)) : SyntheticFragments.Build();
        byte[] bytes = SyntheticNwcFile.Build(FormatVectors.H1, fragments, [[.. FormatVectors.R1, .. cloud]], [120, cloud.Length]);
        var ordinary = Open(bytes, new());
        Assert.Empty(ordinary.Meshes);
        var ids = new List<int>();
        var options = new NwcReaderOptions { OnNodeOccurrence = o => ids.Add(o.Id) };
        using var input = new MemoryStream(bytes);
        var document = asynchronous ? await NwcDocument.OpenAsync(input, options) : NwcDocument.Open(input, options);

        Assert.Equal(Preorder(ordinary.RootNode!).Select(n => n.Id), ids);
        Assert.Null(document.RootNode);
        Assert.Empty(document.Meshes);
        Assert.Empty(document.Transforms);
        Assert.Equal(pointCloud ? 1 : 0, document.Diagnostics.Count(d => d.Code == "pointcloud-reference-skipped"));
        Assert.Equal(ordinary.Diagnostics.Select(d => d.Message), document.Diagnostics.Select(d => d.Message));
    }

    [Fact]
    public void Open_InvalidFragmentLinkIsReportedBeforeTheMeshOptionConflict()
    {
        byte[] fragments = SyntheticFragments.Build(
            new(2, Vector3d.Zero, 1, 2, 4, Rec: 1), new(7, Vector3d.Zero, 1, 2, 4, Rec: 2));
        byte[] bytes = SyntheticNwcFile.Build(FormatVectors.H1, fragments, [FormatVectors.R1], [120]);
        var ordinary = Assert.Throws<InvalidDataException>(() => Open(bytes, new()));
        Assert.Contains("record 2 is outside 1..1", ordinary.Message);
        var error = Assert.Throws<InvalidDataException>(() => Open(bytes,
            new() { OnNodeOccurrence = _ => Assert.Fail("Invalid input was emitted") }));
        Assert.Equal(ordinary.Message, error.Message);
    }

    [Fact]
    public void Open_FragmentsWithoutGeometryFailLikeAnOrdinaryRead()
    {
        byte[] bytes = SyntheticNwcFile.Build(FormatVectors.H1, FormatVectors.F1, [], []);
        var ordinary = Assert.Throws<InvalidDataException>(() => Open(bytes, new()));
        var error = Assert.Throws<InvalidDataException>(() => Open(bytes,
            new() { OnNodeOccurrence = _ => Assert.Fail("Invalid input was emitted") }));
        Assert.Equal(ordinary.Message, error.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Open_WithoutAnIndexedTreeKeepsOrdinaryBehaviour(bool writerFile)
    {
        byte[] bytes = writerFile
            ? NwcDocument.Create(rootNode: new NwcNode { Id = 0, Name = "Root", Class = "Model" }).ToByteArray()
            : SyntheticNwcFile.Build(FormatVectors.H1, null, [], []);
        var document = Open(bytes, new()
        {
            ReadMeshes = false,
            BuildSceneTree = writerFile,
            OnNodeOccurrence = _ => Assert.Fail("No indexed tree is available"),
        });
        Assert.Equal(writerFile, document.RootNode is not null);
    }

    // The mesh rule applies only where the visitor runs: an ordinary read keeps its tree and meshes with the handler set.
    [Fact]
    public void Open_OccurrenceHandlerWithMeshesDoesNotRejectAWriterFile()
    {
        byte[] bytes = NwcDocument.Create(rootNode: new NwcNode { Id = 0, Name = "Root", Class = "Model" }).ToByteArray();
        var document = Open(bytes, new() { OnNodeOccurrence = _ => Assert.Fail("No indexed tree is available") });
        Assert.NotNull(document.RootNode);
    }

    [Fact]
    public void Open_OccurrenceHandlerWithoutATreeKeepsStoredMeshes()
    {
        byte[] bytes = SyntheticNwcFile.Build(FormatVectors.H1, FormatVectors.F1, [FormatVectors.R1], [120]);
        var document = Open(bytes, new()
        {
            BuildSceneTree = false,
            OnNodeOccurrence = _ => Assert.Fail("No tree is built without BuildSceneTree"),
        });
        Assert.Null(document.RootNode);
        Assert.NotEmpty(document.Meshes);
    }
}
