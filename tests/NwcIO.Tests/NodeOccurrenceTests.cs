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

    // A shared subtree, inline and partition properties, a repeated tab, hyperlinks, a sibling pair of one element, an element
    // placed again under another parent, and both sources of IFC ids.
    private static byte[] Model()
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
        return SyntheticNwcFile.Build(hierarchy, null, [], [], partitionProps: props, extraStreams: [("LcOpGuidStore", guids)]);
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
            Assert.Equal(node.Properties.Select(p => (p.Name, p.InternalName, p.Class, p.TabInternalName, p.ValueType, p.Value, p.IntValue)),
                copy.Tabs.SelectMany(t => t.Properties).Select(p => (p.Name, p.InternalName, p.Class, p.TabInternalName, p.ValueType, p.Value, p.IntValue)));
            Assert.Equal(node.Hyperlinks.Select(h => h.ToString()), copy.Links.Select(h => h.ToString()));
        }
    }

    [Fact]
    public void Open_DeliversTheTransformOfANode()
    {
        var hierarchy = HierarchyParserTests.TransformLeafHierarchy();
        byte[] bytes = SyntheticNwcFile.Build(hierarchy, null, [], []);
        var expected = NwcDocument.Open(new MemoryStream(bytes), TreeOnly).RootNode!.Children[0].Children[0].Transform!;
        var transforms = new List<NwcTransform?>();
        NwcDocument.Open(new MemoryStream(bytes), new() { ReadMeshes = false, OnNodeOccurrence = o => transforms.Add(o.Transform) });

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
        var expected = NwcDocument.Open(new MemoryStream(bytes), TreeOnly);
        int calls = 0;
        var document = NwcDocument.Open(new MemoryStream(bytes), new() { ReadMeshes = false, OnNodeOccurrence = _ => calls++ });
        Assert.Equal(8, calls);
        Assert.NotEmpty(expected.Transforms);
        Assert.Equal(expected.Transforms.Select(t => (t.Id, t.Translation)), document.Transforms.Select(t => (t.Id, t.Translation)));

        // Node 1 is a group, so a fragment must not point to it.
        byte[] invalid = SyntheticNwcFile.Build(FormatVectors.H1,
            SyntheticFragments.Build(new Frag(1, Vector3d.Zero, -1, 2, 4, Rec: 1)), [FormatVectors.R1], [120]);
        var ordinary = Assert.Throws<InvalidDataException>(() => NwcDocument.Open(new MemoryStream(invalid), TreeOnly));
        var error = Assert.Throws<InvalidDataException>(() => NwcDocument.Open(new MemoryStream(invalid),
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
        NwcDocument.Open(new MemoryStream(SyntheticNwcFile.Build(hierarchy, null, [], [])), new()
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
        var ordinary = Assert.Throws<InvalidDataException>(() => NwcDocument.Open(new MemoryStream(bytes),
            new() { ReadMeshes = false, MaxExpandedPropertyReferences = limit }));
        var error = Assert.Throws<InvalidDataException>(() => NwcDocument.Open(new MemoryStream(bytes), new()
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
        using var input = new MemoryStream(SyntheticNwcFile.Build(FormatVectors.H1, FormatVectors.F1, [FormatVectors.R1], [120]));
        var options = new NwcReaderOptions { OnNodeOccurrence = _ => Assert.Fail("Unexpected callback") };
        Assert.Contains("ReadMeshes", Assert.Throws<ArgumentException>(() => NwcDocument.Open(input, options)).Message);
        await Assert.ThrowsAsync<ArgumentException>(() => NwcDocument.OpenAsync(input, options));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Open_WithoutAnIndexedTreeKeepsOrdinaryBehaviour(bool writerFile)
    {
        byte[] bytes = writerFile
            ? NwcDocument.Create(rootNode: new NwcNode { Id = 0, Name = "Root", Class = "Model" }).ToByteArray()
            : SyntheticNwcFile.Build(FormatVectors.H1, null, [], []);
        var document = NwcDocument.Open(new MemoryStream(bytes), new()
        {
            ReadMeshes = false,
            BuildSceneTree = writerFile,
            OnNodeOccurrence = _ => Assert.Fail("No indexed tree is available"),
        });
        Assert.Equal(writerFile, document.RootNode is not null);
    }
}
