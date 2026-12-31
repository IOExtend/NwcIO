using System.Reflection;
using NwcIO.Internal;
using NwcIO.Internal.Parsing;
using NwcIO.Model;
using Xunit;

namespace NwcIO.Tests;

public class HierarchyParserTests
{
    [Fact]
    public void Read_DuplicateElementUnderDifferentParents_KeepsBothAsLinkedPlacement()
    {
        var wrote = Begin(1, 2);
        Group(wrote, 1);
        LeafWithX(wrote, 1);
        Group(wrote, 1);
        LeafWithX(wrote, 1);
        var guids = new[] { Guid.NewGuid(), Guid.NewGuid() };

        var nodes = HierarchyParser.Read(End(wrote), "Model", guids: guids);

        var first = nodes[2];
        var linked = nodes[4];
        Assert.True(first.IsElement);
        Assert.False(linked.IsElement);
        Assert.True(linked.IsLinkPlacement);
        Assert.True(linked.Parent!.IsLinkRoot);
        Assert.Same(first, linked.Element);
        Assert.NotSame(first.Parent, linked.Parent);
        Assert.Equal([first, linked], nodes[0].Children.SelectMany(g => g.Children));
    }

    [Fact]
    public void Read_SeveralElementsRepeatedUnderOneGroup_MarkOnlyThatGroupAsLinkRoot()
    {
        var wrote = Begin(1, 2);
        Group(wrote, 2);
        LeafWithX(wrote, 1);
        LeafWithX(wrote, 2);
        Group(wrote, 2);
        LeafWithX(wrote, 1);
        LeafWithX(wrote, 2);
        var guids = new[] { Guid.NewGuid(), Guid.NewGuid() };

        var nodes = HierarchyParser.Read(End(wrote), "Model", guids: guids);

        var second = nodes[4];
        Assert.Equal(2, second.Children.Count);
        Assert.All(second.Children, child => Assert.True(child.IsLinkPlacement));
        Assert.Same(second, Assert.Single(nodes, node => node.IsLinkRoot));
    }

    [Fact]
    public void Read_H1_ExpandsBackReferencedSubtreeInPreorder()
    {
        var nodes = HierarchyParser.Read(FormatVectors.H1, "Model");
        Assert.Equal(Enumerable.Range(0, 8), nodes.Select(n => n.Id));
        Assert.Equal(["Model", "A", "L1", "L2", "B", "A", "L1", "L2"], nodes.Select(n => n.Name));
        Assert.Equal([0, 53, 22, 22, 53, 53, 22, 22], nodes.Select(n => n.Tag));
        Assert.Equal(["Model", "LcTestGroup", "", "", "LcTestGroup", "LcTestGroup", "", ""], nodes.Select(n => n.Class));
        Assert.Equal([nodes[1], nodes[4]], nodes[0].Children);
        Assert.Equal([nodes[2], nodes[3]], nodes[1].Children);
        Assert.Equal([nodes[5]], nodes[4].Children);
        Assert.Equal([nodes[6], nodes[7]], nodes[5].Children);
        Assert.Same(nodes[4], nodes[5].Parent);
        Assert.NotSame(nodes[1], nodes[5]);
        Assert.All(nodes, n => Assert.Empty(n.Properties));
    }

    [Fact]
    public void Read_PropertyTab_MapsItemsToRecords()
    {
        var w = Begin();
        w.New(53);
        w.Str("G");
        Username(w, "Group", "LcTestGroup");
        w.Int(0).Int(0).Int(0).Int(1);
        w.New(22);
        w.Str("W");
        Username(w, "Wall", "LcRevitData_Element");
        w.Int(0).Int(0).Int(2);
        w.New(86);
        w.Str("Element");
        Username(w, "Element tab", "LcRevitData_Element");
        w.Int(0).Int(6);
        int keyArea = Username(w, "Area", "lcArea");
        w.Int(10).Double(2.5);
        int keyMark = Username(w, "Mark", "lcMark");
        w.Int(4).Str("M1");
        int keyCount = Username(w, "Count", "lcCount");
        w.Int(2).Int(7);
        int keyType = Username(w, "Type", "lcType");
        w.Int(8);
        Username(w, "Basic Wall", "lcTypeRef");
        int keyFlag = Username(w, "Flag", "lcFlag");
        w.Int(0);
        int keyBare = Username(w, null, "lcBare");
        w.Int(4).Str("x");
        w.New(86);
        w.Str(null);
        Username(w, "Identity Data", "LcRevitData_Identity");
        w.Int(0).Int(1);
        int keyMark2 = Username(w, "Mark", "lcMark2");
        w.Int(4).Str("M2");
        var bytes = End(w);

        var leaf = HierarchyParser.Read(bytes, "Model")[2];
        Assert.Equal(("W", "LcRevitData_Element", 22), (leaf.Name, leaf.Class, leaf.Tag));
        Assert.Equal(   // Class = tab: stored name first, then the username display name
            [(keyArea, 52, "Area", "Element", 10, "2.5"), (keyMark, 52, "Mark", "Element", 4, "M1"), (keyCount, 52, "Count", "Element", 2, "7"),
             (keyType, 52, "Type", "Element", 8, "Basic Wall"), (keyFlag, 52, "Flag", "Element", 0, (string?)null), (keyBare, 52, "", "Element", 4, "x"),
             (keyMark2, 52, "Mark", "Identity Data", 4, "M2")],
            leaf.Properties.Select(p => (p.FirstInt, p.Tag, p.Name, p.Class, p.ValueType, p.Value)));
        Assert.Equal(
            [("LcRevitData_Element", "lcArea"), ("LcRevitData_Element", "lcMark"), ("LcRevitData_Element", "lcCount"), ("LcRevitData_Element", "lcType"),
             ("LcRevitData_Element", "lcFlag"), ("LcRevitData_Element", "lcBare"), ("LcRevitData_Identity", "lcMark2")],
            leaf.Properties.Select(p => (p.TabInternalName, p.InternalName)));
        Assert.Equal([("Element", "LcRevitData_Element", 6), ("Identity Data", "LcRevitData_Identity", 1)],
            leaf.PropertyTabs.Select(t => (t.Name, t.InternalName, t.Properties.Count)));
        Assert.Same(leaf.PropertyTabs[0].Properties[0], leaf.Properties[0]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Read_LegacyAppearance_KeepsFollowingNodeAttributesAndChildren(bool hasGroups)
    {
        var w = Begin();
        w.New(53);
        w.Str("Assembly");
        Username(w, "Group", "LcTestGroup");
        w.Int(0).Int(0).Int(2);
        w.New(97);
        w.Str("Legacy appearance").Int(0).Int(0);
        if (hasGroups)
        {
            w.Int(1).Str("image").Int(1).Str("file").Int(10).Str("albedo.png");
            w.Int(0);
            w.Int(1).Str("plastic").Int(2);
            w.Str("roughness").Int(3).Double(0.5);
            w.Str("colour").Int(7).Double(0.1).Double(0.2).Double(0.3);
            w.Int(1).Str("layout").Int(1).Str("scale").Int(3).Double(0.25);
            w.Int(0);
        }
        else
        {
            w.Int(0).Int(0).Int(0).Int(0).Int(0);
        }

        Hyperlinks(w);
        w.Int(1);
        Leaf(w, 0, _ => { });

        var nodes = HierarchyParser.Read(End(w), "Model");
        Assert.Equal("a", Assert.Single(nodes[1].Hyperlinks).Name);
        Assert.Same(nodes[1], nodes[2].Parent);
    }

    [Fact]
    public void Read_LegacyAppearance_RejectsAnUnknownFieldType()
    {
        var bytes = GroupWithLeaf(1, w =>
        {
            w.New(97);
            w.Str("Legacy appearance").Int(0).Int(0);
            w.Int(1).Str("group").Int(1).Str("field").Int(99);
            w.Int(0).Int(0).Int(0).Int(0);
        });

        var error = Assert.Throws<InvalidDataException>(() => HierarchyParser.Read(bytes, "Model"));
        Assert.Contains("class-97 field type 99", error.Message);
    }

    [Fact]
    public void Read_ValueType9_IsAString()
    {
        var leaf = HierarchyParser.Read(GroupWithLeaf(1, w =>
        {
            w.New(86);
            w.Str("T");
            Username(w, "T", "lcT");
            w.Int(0).Int(1);
            Username(w, "K", "lcK");
            w.Int(9).Str("ID-9");
        }), "Model")[2];
        Assert.Equal((9, "ID-9"), (leaf.Properties[0].ValueType, leaf.Properties[0].Value));
    }

    [Theory]
    [InlineData(0x02000000, 9_007_199_254_740_993L, 15, "9007199254740993")]
    [InlineData(0x01000000, 9_007_199_254_740_993L, 15, "9007199254740993")]
    [InlineData(0x01000000, 47L, 2, "47")]
    public void Read_64BitPropertyAndDwgHandle_PreservesTheirValues(int flags, long handle, int handleType, string handleText)
    {
        const long value = 9_007_199_254_740_993;
        var hierarchy = Begin(roots: [1]);
        Group(hierarchy, 1);
        Leaf(hierarchy, 2, w =>
        {
            w.New(86);
            w.Str("T");
            Username(w, "T", "lcT");
            w.Int(0).Int(1);
            Username(w, "K", "lcK");
            w.Int(15).Long(-value);
            w.Null();
        });
        var props = new LcGraphWriter();
        props.New(66);
        props.Str(null);
        Username(props, "Handle", "LcOpDwgEntityAttrib");
        props.Int(flags).Long(handle);
        var leaf = HierarchyParser.Read(End(hierarchy), "Model", partitionProps: () => [props.ToArray()])[2];

        Assert.Equal([(15, "-9007199254740993", (long?)-value), (handleType, handleText, handleType == 15 ? (long?)handle : null)],
            leaf.Properties.Select(p => (p.ValueType, p.Value, p.IntValue)));
    }

    [Theory]
    [InlineData("LcDgnElementId", 1L << 40, 15)]
    [InlineData("LcDgnDMRSAttribute", long.MinValue, 15)]
    [InlineData("LcDgnElementId", 0L, 15)]
    [InlineData("LcDgnElementId", 47L, 2)]
    public void Read_DgnElementId_KeepsThe64BitValue(string key, long value, int valueType)
    {
        var record = Assert.Single(ReadWithRoot(props => ElementId(props, key, value)).Properties);

        Assert.Equal((valueType, value.ToString(System.Globalization.CultureInfo.InvariantCulture), valueType == 15 ? (long?)value : null),
            (record.ValueType, record.Value, record.IntValue));
    }

    [Fact]
    public void Read_WideElementIdOfAnotherKey_Throws()
    {
        var error = Assert.Throws<InvalidDataException>(() => ReadWithRoot(props => ElementId(props, "LcRevitId", 1L << 40)));
        Assert.Contains("class-66 value 1099511627776 is outside", error.Message);
    }

    [Fact]
    public void Read_LegacyAppearanceRoot_FillsItsSlot()
        => Assert.Empty(ReadWithRoot(props =>
        {
            props.New(97);
            props.Str("Legacy appearance").Int(0).Int(0);
            props.Int(1).Str("plastic").Int(1).Str("roughness").Int(3).Double(0.5);
            props.Int(0).Int(0).Int(0).Int(0);
        }).Properties);

    // The name's length moves the 16 bytes, which start at a multiple of 8 in one row and four bytes past it in the other.
    [Theory]
    [InlineData(null)]
    [InlineData("name")]
    public void Read_Class180Root_FillsItsSlot(string? name)
        => Assert.Empty(ReadWithRoot(props =>
        {
            props.New(180);
            props.Str(name).Int(0).Int(0).Int(1).Int(2).Int(3).Int(4);
        }).Properties);

    [Theory]
    [InlineData(1, 0)]
    [InlineData(0, 1)]
    public void Read_Class180RootWithAnotherHeader_Throws(int first, int second)
    {
        var error = Assert.Throws<InvalidDataException>(() => ReadWithRoot(props =>
        {
            props.New(180);
            props.Str(null).Int(first).Int(second).Int(0).Int(0).Int(0).Int(0);
        }));
        Assert.Contains("unsupported class-180 header", error.Message);
    }

    // A leaf whose two null slots take the given root and then a one-item class-86 tab, which must still be found. Returns the
    // leaf's tabs without that last one.
    private static (IReadOnlyList<NwcPropertyRecord> Properties, int Tabs) ReadWithRoot(Action<LcGraphWriter> root)
    {
        var hierarchy = Begin(roots: [2]);
        Group(hierarchy, 1);
        Leaf(hierarchy, 2, w => w.Null().Null());
        var props = new LcGraphWriter();
        root(props);
        PropertyTab(props, 1);
        var leaf = HierarchyParser.Read(End(hierarchy), "Model", partitionProps: () => [props.ToArray()])[2];
        Assert.Equal("K", leaf.Properties[^1].Name);
        return ([.. leaf.Properties.SkipLast(1)], leaf.PropertyTabs.Count - 1);
    }

    private static void ElementId(LcGraphWriter w, string key, long value)
    {
        w.New(66);
        w.Str(null);
        Username(w, "Id", key);
        w.Int(0x01000000).Long(value);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    public void Read_DwgMaterialUsernameBackReference_ConsumesMarkerAndKeepsNextAttribute(int markerOffset)
    {
        var w = Begin();
        Group(w, 2);
        int materialKey = 0;
        Leaf(w, 1, leaf =>
        {
            leaf.New(31);
            leaf.Str("Grey");
            materialKey = Username(leaf, "Material", "LcOaMaterial");
            leaf.Int(0);
            Doubles(leaf, 14);
        });
        string expectedName = "";
        Leaf(w, 2, leaf =>
        {
            leaf.New(31);
            expectedName = leaf.ToArray(padTo8: false).Length % 8 == markerOffset ? "Blue" : "Green";
            leaf.Str(expectedName).Ref(materialKey);
            Assert.Equal(markerOffset, leaf.ToArray(padTo8: false).Length % 8);
            leaf.Int(0);
            Doubles(leaf, 14);
            PropertyTab(leaf, 1);
        });

        byte[] bytes = End(w);
        var nodes = HierarchyParser.Read(bytes, "Model");
        Assert.Equal<string?>([null, null, "Grey", expectedName],
            HierarchyParser.ReadLeafMaterials(bytes, 0, () => null, 2, null, default).AsEnumerable());
        Assert.Equal("Grey", nodes[2].MaterialName);
        Assert.Equal(expectedName, nodes[3].MaterialName);
        Assert.Single(nodes[3].Properties);
    }

    [Theory]
    [InlineData(0x80, 'B', true)]
    [InlineData(0x00, 'B', false)]
    [InlineData(0x80, '\u00FF', false)]
    public void Read_MaterialNameWithSurrogate_ReplacesOnlyTheSurrogate(int lastByte, char suffixByte, bool validSurrogate)
    {
        byte[] hierarchy = GroupWithLeaf(2, w =>
        {
            w.New(31);
            w.Int(5).Int(0xB0ED41 | (lastByte << 24)).Int(suffixByte);
            Doubles(w, 15);
            PropertyTab(w, 1);
        });

        if (!validSurrogate)
        {
            AssertRule("string is not valid UTF-8", hierarchy);
            return;
        }

        var leaf = HierarchyParser.Read(hierarchy, "Model")[2];
        Assert.Equal("A\uFFFDB", leaf.MaterialName);
        Assert.Single(leaf.Properties);
    }

    [Theory]
    [InlineData("json")]
    [InlineData("extra")]
    [InlineData("item")]
    [InlineData("path")]
    [InlineData("embedded.png")]
    public void ReadMaterialJson_IgnoredStringsStillRequireValidUtf8(string ignoredString)
    {
        byte[] bytes = new LcGraphWriter()
            .Str("json").Str("extra").Int(1)
            .Str("item").Int(1).Str("path").Str("embedded.png")
            .Long(3).Int(0x00332211)
            .ToArray(padTo8: false);
        var reader = new LcObjectReader(bytes, "material");
        HierarchyParser.ReadMaterialJson(reader, readTexture: false);
        Assert.Equal(bytes.Length, reader.Position);

        int offset = bytes.AsSpan().IndexOf(System.Text.Encoding.UTF8.GetBytes(ignoredString));
        Assert.True(offset >= 0);
        bytes[offset] = 0xFF;

        var error = Assert.Throws<InvalidDataException>(() =>
            HierarchyParser.ReadMaterialJson(new LcObjectReader(bytes, "material"), readTexture: false));

        Assert.EndsWith(": string is not valid UTF-8", error.Message);
    }

    [Fact]
    public void Read_ExtraWithSharedMaterial_KeepsFollowingProperty()
    {
        var shared = new LcGraphWriter().Int(3).Null().Null();
        shared.New(185);
        shared.Str(null).Str(null).Int(0);
        byte[] hierarchy = GroupWithLeaf(2, w =>
        {
            w.New(200);
            w.Str(null).Int(0).Int(0).Int(2);
            PropertyTab(w, 1);
        });
        var table = new SharedNodeTable(shared.ToArray(), readTextures: false);

        var nodes = HierarchyParser.Read(hierarchy, "Model", sharedNodes: table);

        Assert.Single(nodes[2].Properties);
    }

    // Index 1 directly before a new object: only the shared table tells it from a back-reference.
    [Fact]
    public void Read_ExtraWithSharedIndexOne_KeepsFollowingProperty()
    {
        var shared = new LcGraphWriter().Int(2).Null();
        shared.New(185);
        shared.Str(null).Str(null).Int(0);
        byte[] hierarchy = GroupWithLeaf(2, w =>
        {
            w.New(200);
            w.Str("Finish").Int(0).Int(0).Int(1);
            PropertyTab(w, 1);
        });
        var table = new SharedNodeTable(shared.ToArray(), readTextures: false);

        var nodes = HierarchyParser.Read(hierarchy, "Model", sharedNodes: table);

        Assert.Single(nodes[2].Properties);
        AssertRule("back-reference to unknown id 106", hierarchy);
    }

    [Theory]
    [InlineData(182)]
    [InlineData(185)]
    public void Read_ExtraWithAssetBackReference_TakesPrecedenceOverSharedIndexOne(int assetClass)
    {
        var shared = new LcGraphWriter().Int(2).Null();
        shared.New(185);
        shared.Str(null).Str(null).Int(0);
        byte[] hierarchy = GroupWithLeaf(3, w =>
        {
            w.New(200);
            w.Str("First").Int(0).Int(0);
            int asset = w.New(assetClass);
            w.Str("Library").Str("Asset").Int(0);
            if (assetClass == 182)
            {
                w.New(183);
                w.Str("Schema").Str("Asset").Str("<AssetSchema/>").Null();
                w.Int(0).Int(0).Int(0).Int(0); // GUID
                w.Int(0).Int(0).Int(0);        // three empty string lists
                w.Str("Identifier").Str("Swatch").Str("Description");
            }

            w.New(200);
            w.Str("Second").Int(0).Int(0).Ref(asset);
            PropertyTab(w, 1);
        });
        var table = new SharedNodeTable(shared.ToArray(), readTextures: false);

        var nodes = HierarchyParser.Read(hierarchy, "Model", sharedNodes: table);

        Assert.Single(nodes[2].Properties);
    }

    [Fact]
    public void Read_ByLayerWithoutMaterialAsset_KeepsFollowingProperty()
    {
        byte[] hierarchy = GroupWithLeaf(2, w =>
        {
            w.New(200);
            w.Str("ByLayer").Int(0).Int(0).Null();
            PropertyTab(w, 1);
        });

        var nodes = HierarchyParser.Read(hierarchy, "Model");

        Assert.Single(nodes[2].Properties);
    }

    [Theory]
    [InlineData(-1, null)]
    [InlineData(0, "Finish")]
    [InlineData(1, "Finish")]
    public void Read_Class200Selector_PreservesFollowingPartitionProperty(int selector, string? name)
    {
        var hierarchy = Begin(roots: [1]);
        Partition(hierarchy, "P", 1, w => Leaf(w, 3, leaf =>
        {
            leaf.New(200);
            leaf.Str(name).Int(0).Int(0).Int(selector);
            leaf.Null();
            PropertyTab(leaf, 2);
        }));
        var props = new LcGraphWriter();
        PropertyTab(props, 1);

        var nodes = HierarchyParser.Read(End(hierarchy), "Model", partitionProps: () => [props.ToArray()]);

        Assert.Equal([1, 2], nodes[2].PropertyTabs.Select(tab => tab.Properties.Count));
    }

    [Fact]
    public void Read_Class200Selector_KeepsFollowingGroup()
    {
        var w = Begin();
        Group(w, 2);
        Leaf(w, 1, leaf =>
        {
            leaf.New(200);
            leaf.Str("Finish").Int(0).Int(0).Int(1);
        });
        Group(w, 1);
        Leaf(w, 0, _ => { });

        var nodes = HierarchyParser.Read(End(w), "Model");

        Assert.Equal(["Model", "G", "L", "G", "L"], nodes.Select(n => n.Name));
        Assert.Same(nodes[1], nodes[3].Parent);
    }

    [Fact]
    public void Read_Class200WithAssetBackReference_PreservesFollowingProperty()
    {
        byte[] hierarchy = GroupWithLeaf(3, w =>
        {
            w.New(200);
            w.Str("Finish").Int(0).Int(0);
            int asset = w.New(185);
            w.Str("{}").Str(null).Int(0);
            w.New(200);
            w.Str("Alternate finish").Int(0).Int(0).Ref(asset);
            PropertyTab(w, 1);
        });

        Assert.Single(HierarchyParser.Read(hierarchy, "Model")[2].Properties);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Read_PartitionPublishMetadata_KeepsFollowingProperty(bool hasUsername)
    {
        var hierarchy = Begin(roots: [2]);
        Group(hierarchy, 1);
        Leaf(hierarchy, 2, w => w.Null().Null());
        var props = new LcGraphWriter();
        PublishAttribute(props, hasUsername);
        PropertyTab(props, 1);

        var leaf = HierarchyParser.Read(End(hierarchy), "Model", partitionProps: () => [props.ToArray()])[2];

        Assert.Equal("K", Assert.Single(leaf.Properties).Name);
        Assert.Single(leaf.PropertyTabs);
    }

    [Fact]
    public void Read_TruncatedPartitionPublishMetadata_Throws()
    {
        var hierarchy = Begin(roots: [1]);
        Group(hierarchy, 1);
        Leaf(hierarchy, 1, w => w.Null());
        var props = new LcGraphWriter();
        PublishAttribute(props, hasUsername: false);
        var truncated = props.ToArray(padTo8: false)[..^sizeof(int)];

        var error = Assert.Throws<InvalidDataException>(() =>
            HierarchyParser.Read(End(hierarchy), "Model", partitionProps: () => [truncated]));

        Assert.Contains("i32 passes the end of the data", error.Message);
    }

    [Fact]
    public void Read_EncodedSurrogates_InNodeAndPartitionProperty()
    {
        var hierarchy = Begin(roots: [1]);
        Group(hierarchy, 1);
        hierarchy.New(22);
        hierarchy.Int(5).Int(unchecked((int)0x80B0ED41)).Int('B');
        Username(hierarchy, "Leaf", "LcTestLeaf");
        hierarchy.Int(0).Int(0).Int(1).Null();

        var props = new LcGraphWriter();
        props.New(86);
        props.Str("Details");
        int key = Username(props, "Note", "LcNote");
        props.Int(0).Int(2);
        props.Ref(key).Int(4).Int(6).Int(unchecked((int)0x80B0ED41)).Int(0xA9C3); // A, encoded low surrogate, é
        props.Ref(key).Int(4).Str("Following value");

        var leaf = HierarchyParser.Read(End(hierarchy), "Model", partitionProps: () => [props.ToArray()])[2];

        Assert.Equal("A\uFFFDB", leaf.Name);
        Assert.Equal(["A\uFFFDé", "Following value"], leaf.Properties.Select(p => p.Value));
    }

    [Fact]
    public void Read_ValueType5_IsDateTimeFromUnixSeconds()
    {
        var leaf = HierarchyParser.Read(GroupWithLeaf(1, w =>
        {
            w.New(86);
            w.Str("T");
            Username(w, "T", "lcT");
            w.Int(0).Int(1);
            Username(w, "CreatedDate", "lcDate");
            w.Int(5).Long(1775044800L); // 2026-04-01T12:00:00Z
        }), "Model")[2];
        Assert.Equal((5, "2026-04-01T12:00:00Z"), (leaf.Properties[0].ValueType, leaf.Properties[0].Value));
    }

    [Fact]
    public void Read_ValueType12And13_Are3DAnd2DPoints()
    {
        var leaf = HierarchyParser.Read(GroupWithLeaf(1, w =>
        {
            w.New(86);
            w.Str("T");
            Username(w, "T", "lcT");
            w.Int(0).Int(2);
            Username(w, "P3", "lcP3");
            w.Int(12).Double(10.5).Double(20.5).Double(30.5);
            Username(w, "P2", "lcP2");
            w.Int(13).Double(0.25).Double(0.75);
        }), "Model")[2];
        Assert.Equal((12, "(10.5, 20.5, 30.5)"), (leaf.Properties[0].ValueType, leaf.Properties[0].Value));
        Assert.Equal((13, "(0.25, 0.75)"), (leaf.Properties[1].ValueType, leaf.Properties[1].Value));
    }

    [Fact]
    public void Read_EveryAttributeClass_ParsesAndKeepsOnlyProperties()
    {
        var bytes = GroupWithLeaf(6, w =>
        {
            w.New(31);
            w.Str("m");
            Doubles(w, 15);
            w.New(40);
            w.Str(null).Int(0).Int(131072);
            Doubles(w, 3);
            w.New(41);
            w.Str(null).Int(0).Int(131072);
            Doubles(w, 3 + 4);
            w.New(39);
            w.Str(null).Int(0).Int(131072);
            Doubles(w, 9 + 3);
            w.Int(0);
            Hyperlinks(w);
            Extra(w);
        });

        var nodes = HierarchyParser.Read(bytes, "Model");
        Assert.Equal([0, 53, 22], nodes.Select(n => n.Tag));
        Assert.Empty(nodes[2].Properties);
    }

    [Theory]
    [InlineData("trailingIntIn79", "hierarchy tail is not 1")]                    // the parser meets 7 where the tail must be 1
    [InlineData("payloadPad185", "pad after the bytes is not zero")]              // the 185 item with its pad byte 0x01
    [InlineData("itemFlag185", "class-185 item flag 2 is neither 0 nor 1")]      // the 185 item with e = 2
    [InlineData("lengthNegative185", "byte length -1 is negative")]               // the 185 item with length -1
    [InlineData("payloadPastEnd185", "1000 bytes pass the end of the data")]      // the 185 item with length 1000
    [InlineData("valueType99", "property value type 99 is unknown")]              // unknown class-86 value type
    public void Read_AttributeDefect_Throws(string defect, string rule) => AssertRule(rule, Defective(defect));

    [Theory]
    [InlineData("topLevelLeaf", "class 22, which this slot does not allow")]          // root's top-level slot holds a new 22 (observed: 53 or 32 only)
    [InlineData("extra200NullWithFlags", "null pointer in class-200 asset")]
    [InlineData("extra200UnknownAsset", "back-reference to unknown id 999")]
    public void Read_SlotFamilyDefect_Throws(string defect, string rule) => AssertRule(rule, Defective(defect));

    [Fact]
    public void Read_ErrorNamesTheObjectsBeingRead()
    {
        var message = Assert.Throws<InvalidDataException>(() => HierarchyParser.Read(Defective("payloadPastEnd185"), "Model")).Message;

        Assert.Equal(
            "LcOpNwdLogicalHierarchy at byte 232, in class 185 object 106 (body from byte 172), inside class 200 object 105, inside class 22 object 103 and 1 outer object: 1000 bytes pass the end of the data",
            message);
    }

    [Fact]
    public void Read_ShallowStream_AllocatesOnlyASmallFrameBuffer()
    {
        var w = new LcGraphWriter();
        w.New(53);
        w.Int(7);
        var bytes = w.ToArray();

        long before = GC.GetAllocatedBytesForCurrentThread();
        var reader = new LcObjectReader(bytes, "Test");
        bool hasBody = reader.TryReadPointer([53], _ => reader.ReadInt32(), out int body);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(hasBody);
        Assert.Equal(7, body);
        Assert.InRange(allocated, 0, 2048);
    }

    [Fact]
    public void Read_ValuePointer_DistinguishesNullFromStoredZeroAndBackReference()
    {
        var w = new LcGraphWriter();
        w.Null();
        int id = w.New(53);
        w.Int(0);
        w.Ref(id);
        var reader = new LcObjectReader(w.ToArray(), "Test");

        bool hasNullValue = reader.TryReadPointer([53], _ => reader.ReadInt32(), out int nullValue);
        bool hasStoredZero = reader.TryReadPointer([53], _ => reader.ReadInt32(), out int storedZero);
        bool hasBackReference = reader.TryReadPointer([53], _ => reader.ReadInt32(), out int backReference);

        Assert.False(hasNullValue);
        Assert.Equal(0, nullValue);
        Assert.True(hasStoredZero);
        Assert.Equal(0, storedZero);
        Assert.True(hasBackReference);
        Assert.Equal(0, backReference);
    }

    [Fact]
    public void Read_DeepChain_NamesOnlyTheInnerObjects()
    {
        var w = Begin();
        for (int i = 0; i < 2000; i++)
        {
            Group(w, 1);
        }

        Leaf(w, 0, _ => { });
        var message = Assert.Throws<InvalidDataException>(() => HierarchyParser.Read(End(w), "Model")).Message;

        Assert.Matches(@", inside class \d+ object \d+, inside class \d+ object \d+ and 253 outer objects: nesting deeper than 256$", message);
    }

    [Fact]
    public void Read_DeepChain_ThrowsBeforeStackExhaustion()
    {
        var w = Begin();
        for (int i = 0; i < 2000; i++)
        {
            Group(w, 1);
        }

        Leaf(w, 0, _ => { });
        var bytes = End(w);

        Assert.Contains("nesting deeper than 256", Assert.Throws<InvalidDataException>(() => HierarchyParser.Read(bytes, "Model")).Message);
    }

    [Fact]
    public void Read_DeepExpansionThroughBackReference_Throws()
    {
        // parse nesting stays near 200, but the second chain ends in the first one, so the expanded tree is 302 levels deep
        var w = Begin(n: 2);
        int first = w.Next;
        for (int i = 0; i < 200; i++)
        {
            Group(w, 1);
        }

        Leaf(w, 0, _ => { });
        for (int i = 0; i < 100; i++)
        {
            Group(w, 1);
        }

        w.Ref(first);
        var bytes = End(w);

        Assert.Contains("exceeds 256 levels", Assert.Throws<InvalidDataException>(() => HierarchyParser.Read(bytes, "Model")).Message);
    }

    [Fact]
    public void Read_Hyperlinks_PopulatesNodeHyperlinks()
    {
        var bytes = GroupWithLeaf(1, w =>
        {
            w.New(79);
            w.Str("h").Int(0).Int(0).Int(2);
            // Item 1: Name "Site Plan", Url "https://example.com/plan", Category "Documentation", 2 attachment points
            w.Str("Site Plan").Str("https://example.com/plan");
            Username(w, "Documentation", "LcDocumentation");
            w.Int(2);
            w.Double(10.0).Double(20.0).Double(30.0);
            w.Double(40.0).Double(50.0).Double(60.0);

            // Item 2: Name "Specs", Url "file://specs.pdf", null category, 0 attachment points
            w.Str("Specs").Str("file://specs.pdf").Null().Int(0);
        });

        var nodes = HierarchyParser.Read(bytes, "Model");
        var leaf = Assert.Single(nodes[1].Children);
        Assert.Equal(2, leaf.Hyperlinks.Count);

        var link1 = leaf.Hyperlinks[0];
        Assert.Equal("Site Plan", link1.Name);
        Assert.Equal("https://example.com/plan", link1.Url);
        Assert.Equal("Documentation", link1.Category);
        Assert.Equal(2, link1.AttachmentPoints.Count);
        Assert.Equal(new NwcIO.Model.Vector3d(10.0, 20.0, 30.0), link1.AttachmentPoints[0]);
        Assert.Equal(new NwcIO.Model.Vector3d(40.0, 50.0, 60.0), link1.AttachmentPoints[1]);
        Assert.Equal("Site Plan: https://example.com/plan", link1.ToString());

        var link2 = leaf.Hyperlinks[1];
        Assert.Equal("Specs", link2.Name);
        Assert.Equal("file://specs.pdf", link2.Url);
        Assert.Null(link2.Category);
        Assert.Empty(link2.AttachmentPoints);
        Assert.Equal("Specs: file://specs.pdf", link2.ToString());
    }

    [Fact]
    public void Read_Hyperlinks_IgnoredWhenIncludePropertiesFalse()
    {
        var bytes = GroupWithLeaf(1, w =>
        {
            w.New(79);
            w.Str("h").Int(0).Int(0).Int(1);
            w.Str("Link").Str("https://example.com").Null().Int(0);
        });

        var nodes = HierarchyParser.Read(bytes, "Model", includeProperties: false);
        var leaf = Assert.Single(nodes[1].Children);
        Assert.Empty(leaf.Hyperlinks);
    }

    // H1 byte edits (offsets from the H1 layout in FormatVectors)
    [Theory]
    [InlineData(260, 107, "back-reference to unfinished object 107")]                     // B's child -> B itself (unfinished)
    [InlineData(260, 999, "back-reference to unknown id 999")]                            // back-reference to an unknown id
    [InlineData(264, 2, "hierarchy tail is not 1")]                                       // tail [2]
    [InlineData(268, 1, "end pad is not zero")]                                           // non-zero tail pad
    [InlineData(192, 103, "back-reference to class 40, which this slot does not allow")]  // L2 username -> class-40 object
    [InlineData(80, 45, "class 45, which this slot does not allow")]                      // unknown class 45
    [InlineData(12, int.MaxValue, "count 2147483647 is negative or exceeds the remaining bytes")] // count beyond remaining bytes
    [InlineData(256, 0, "null pointer in class-53 child")]
    public void Read_InvalidGraph_Throws(int offset, int value, string rule)
        => AssertRule(rule, FormatVectors.Patched(FormatVectors.H1, offset, BitConverter.GetBytes(value)));

    [Theory]
    [InlineData(29, 0x01, "pad after the bytes is not zero")]   // string pad of A's name
    [InlineData(28, 0xFF, "string is not valid UTF-8")]         // invalid UTF-8 in A's name
    public void Read_InvalidString_Throws(int offset, byte value, string rule)
        => AssertRule(rule, FormatVectors.Patched(FormatVectors.H1, offset, [value]));

    [Fact]
    public void Read_PartitionNode_ReadsLikeAGroupNamedAfterItsFile()
    {
        var nodes = HierarchyParser.Read(PartitionHierarchy(), "Model");

        Assert.Equal(2, nodes.Count);
        Assert.Equal("P", nodes[1].Name);
        Assert.Equal("LcOaPartition", nodes[1].Class);
        Assert.Equal(32, nodes[1].Tag);
        Assert.Same(nodes[0], nodes[1].Parent);
    }

    // Two partitions, each with a leaf: the trailer of the first ends where the second starts
    [Fact]
    public void Read_TwoPartitionsWithLeaves_ReadsBothSubtrees()
    {
        var w = Begin(n: 2);
        Partition(w, "a.x", 1, l => Leaf(l, 0, _ => { }));
        Partition(w, "bb.x", 1, l => Leaf(l, 0, _ => { }));

        var nodes = HierarchyParser.Read(End(w), "Model");

        Assert.Equal(["Model", "a.x", "L", "bb.x", "L"], nodes.Select(n => n.Name));
        Assert.Same(nodes[3], nodes[4].Parent);
    }

    [Fact]
    public void Read_NamedGroupWithoutUsername_KeepsNameAndChildMaterial()
    {
        var w = Begin();
        w.New(53);
        w.Str("G").Null().Int(0).Int(0).Int(0).Int(1);
        Leaf(w, 1, leaf =>
        {
            leaf.New(31);
            leaf.Str("Blue");
            Doubles(leaf, 15);
        });

        var nodes = HierarchyParser.Read(End(w), "Model");

        Assert.Equal(["Model", "G", "L"], nodes.Select(n => n.Name));
        Assert.Equal("", nodes[1].Class);
        Assert.Same(nodes[1], nodes[2].Parent);
        Assert.Equal("LcTestLeaf", nodes[2].Class);
        Assert.Equal("Blue", nodes[2].MaterialName);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void Read_AnonymousGroupWithChild_PreservesTopologyAndMaterial(int flags)
    {
        var w = Begin();
        Group(w, 2);
        w.New(53);
        w.Str(null).Null().Int(flags).Int(0).Int(0).Int(1);
        Leaf(w, 1, leaf =>
        {
            leaf.New(31);
            leaf.Str("Blue");
            Doubles(leaf, 15);
        });
        Leaf(w, 0, _ => { });

        var nodes = HierarchyParser.Read(End(w), "Model");

        Assert.Equal(["Model", "G", "", "L", "L"], nodes.Select(n => n.Name));
        Assert.Equal("", nodes[2].Class);
        Assert.Equal(53, nodes[2].Tag);
        Assert.Same(nodes[1], nodes[2].Parent);
        Assert.Same(nodes[2], nodes[3].Parent);
        Assert.Same(nodes[1], nodes[4].Parent);
        Assert.Equal("LcTestLeaf", nodes[3].Class);
        Assert.Equal("Blue", nodes[3].MaterialName);
    }

    [Fact]
    public void Read_AnonymousGroupWithMultipleChildren_StillRequiresUsername()
    {
        var w = Begin();
        w.New(53);
        w.Str(null).Null().Int(0).Int(0).Int(0).Int(2);
        Leaf(w, 0, _ => { });
        Leaf(w, 0, _ => { });
        AssertRule("null pointer in class-53 node username", End(w));
    }

    [Fact]
    public void Read_AnonymousGroupWithMultipleChildren_RequiresUsernameBeforeChildProperties()
    {
        var w = Begin(roots: [1]);
        w.New(53);
        w.Str(null).Null().Int(0).Int(0).Int(0).Int(2);
        Leaf(w, 1, leaf => leaf.Null());
        Leaf(w, 0, _ => { });
        bool loaded = false;

        var error = Assert.Throws<InvalidDataException>(() => HierarchyParser.Read(End(w), "Model", partitionProps: () =>
        {
            loaded = true;
            return null;
        }));

        Assert.False(loaded);
        Assert.EndsWith(": null pointer in class-53 node username", error.Message);
    }

    [Fact]
    public void Read_AnonymousGroupWithAttribute_StillRequiresUsername()
    {
        var w = Begin();
        w.New(53);
        w.Str(null).Null().Int(0).Int(0).Int(1);
        w.New(31);
        w.Str("Blue");
        Doubles(w, 15);
        w.Int(1);
        Leaf(w, 0, _ => { });
        AssertRule("null pointer in class-53 node username", End(w));
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(-1, false)]
    public void Read_AnonymousGroupWithElementIndex_StillRequiresUsername(int x, bool hasGuid)
    {
        var w = Begin();
        w.New(53);
        w.Str(null).Null().Int(0).Int(x).Int(0).Int(1);
        Leaf(w, 0, _ => { });
        IReadOnlyList<Guid>? guids = hasGuid ? [Guid.NewGuid()] : null;
        AssertRule("null pointer in class-53 node username", End(w), guids);
    }

    [Fact]
    public void Read_AnonymousGroupWithNegativeAttributeCount_StillRequiresUsername()
    {
        var w = Begin();
        w.New(53);
        w.Str(null).Null().Int(0).Int(0).Int(-1);
        AssertRule("null pointer in class-53 node username", End(w));
    }

    [Fact]
    public void Read_AnonymousGroupWithExcessiveChildCount_StillRequiresUsername()
    {
        var w = Begin();
        w.New(53);
        w.Str(null).Null().Int(0).Int(0).Int(0).Int(int.MaxValue);
        AssertRule("null pointer in class-53 node username", End(w));
    }

    // Flags, X, Y and child count: the stream ends inside them, or they declare two children.
    [Theory]
    [InlineData(new int[0])]
    [InlineData(new[] { 0 })]
    [InlineData(new[] { 0, 0 })]
    [InlineData(new[] { 0, 0, 0 })]
    [InlineData(new[] { 0, 0, 0, 2 })]
    public void Read_IneligibleAnonymousGroup_ReportsUsernameSlotAndOffset(int[] header)
    {
        var w = Begin();
        w.New(53);
        w.Str(null).Null();
        foreach (int word in header)
        {
            w.Int(word);
        }

        var error = Assert.Throws<InvalidDataException>(() => HierarchyParser.Read(w.ToArray(padTo8: false), "Model"));

        Assert.Equal(
            "LcOpNwdLogicalHierarchy at byte 32, in class 53 object 101 (body from byte 24): null pointer in class-53 node username",
            error.Message);
    }

    [Fact]
    public void Read_EligibleAnonymousGroupWithMissingChildPointer_ReportsCountBounds()
    {
        var w = Begin();
        w.New(53);
        w.Str(null).Null().Int(0).Int(0).Int(0).Int(1);
        w.Int(1);
        AssertRule("count 1 is negative or exceeds the remaining bytes", w.ToArray(padTo8: false));
    }

    [Theory]
    [InlineData(53, null)]
    [InlineData(53, "")]
    [InlineData(22, "L")]
    [InlineData(32, "P")]
    public void Read_NullNodeUsername_IdentifiesRequiredSlot(int classId, string? name)
    {
        var w = Begin();
        if (classId == 22) Group(w, 1);
        w.New(classId);
        if (classId == 32) w.Str("");
        w.Str(name).Null().Int(0).Int(0).Int(0).Int(0);
        AssertRule($"null pointer in class-{classId} node username", End(w));
    }

    [Fact]
    public void Read_NamedGroupWithInvalidUsername_RejectsWrongClass()
    {
        var w = Begin();
        w.New(53);
        w.Str("G");
        w.New(22);
        AssertRule("class 22, which this slot does not allow", End(w));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Read_ShortNestedTrailer_LeavesSiblingOrParentTrailer(bool sibling)
    {
        var w = Begin();
        Partition(w, "outer", sibling ? 2 : 1, children =>
        {
            Partition(children, "inner", 0, _ => { }, shortTrailer: true);
            if (sibling) Leaf(children, 0, _ => { });
        });
        var nodes = HierarchyParser.Read(End(w), "Model");
        Assert.Equal(sibling ? 4 : 3, nodes.Count);
        Assert.Equal("inner", nodes[2].Name);
    }

    // The first row's child has a full trailer whose words are 0 and 2; the parent's own trailer starts with 2 as well.
    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 2)]
    public void Read_LastNestedChild_IsToldFromTheParentTrailer(bool shortTrailer, int parentLights)
    {
        var w = Begin();
        Action<LcGraphWriter>[] lights = [.. Enumerable.Repeat<Action<LcGraphWriter>>(p => PartitionLight(p), parentLights)];
        Partition(w, "outer", 1, children => Partition(children, "inner", 0, _ => { }, shortTrailer: shortTrailer,
            trailerFlags: 0, trailerWord: 2), lights: lights);

        var nodes = HierarchyParser.Read(End(w), "Model");

        Assert.Equal(["Model", "outer", "inner"], nodes.Select(n => n.Name));
    }

    [Fact]
    public void Read_NestedPartitions_KeepsParentsAndPreorder()
    {
        var w = Begin(n: 2);
        Partition(w, "outer.nwd", 2, children =>
        {
            Partition(children, "inner.nwd", 1, child => Leaf(child, 1, leaf =>
            {
                leaf.New(66);
                leaf.Str(null);
                Username(leaf, "Handle", "LcOpDwgEntityAttrib");
                leaf.Int(0).Long(4294967296L);
            }));
            Leaf(children, 0, _ => { });
        });
        Partition(w, "following.nwd", 0, _ => { });

        var nodes = HierarchyParser.Read(End(w), "Model");

        Assert.Equal(["Model", "outer.nwd", "inner.nwd", "L", "L", "following.nwd"], nodes.Select(n => n.Name));
        Assert.Equal("LcOaPartition", nodes[2].Class);
        Assert.Same(nodes[1], nodes[2].Parent);
        Assert.Same(nodes[2], nodes[3].Parent);
        Assert.Equal(4294967296L, Assert.Single(nodes[3].Properties).IntValue);
        Assert.Same(nodes[1], nodes[4].Parent);
    }

    [Fact]
    public void Read_GroupStillRejectsPartitionChild()
    {
        var w = Begin();
        Group(w, 1);
        Partition(w, "nested", 0, _ => { });
        AssertRule("class 32, which this slot does not allow", End(w));
    }

    [Fact]
    public void Read_PartitionLights_PreserveTheFollowingPartition()
    {
        var w = Begin(n: 2);
        Partition(w, "A", 1, p => Leaf(p, 0, _ => { }), lights:
        [
            p => PartitionLight(p, selector: -1),
            p => PartitionLight(p, selector: 0),
            p => PartitionLight(p, selector: 1),
            p => PartitionLight(p, assetClass: 185),
        ]);
        Partition(w, "B", 0, _ => { });

        var nodes = HierarchyParser.Read(End(w), "Model");
        Assert.Equal(["Model", "A", "L", "B"], nodes.Select(node => node.Name));
    }

    [Fact]
    public void Read_ShortAssetLightFollowedByNewLight_PreservesPartitionBoundaries()
    {
        var w = Begin(n: 2);
        Partition(w, "A", 0, _ => { }, lights:
        [
            p => PartitionLight(p, assetClass: 185, tailDoubles: 12),
            p => PartitionLight(p, assetClass: 185),
        ]);
        Partition(w, "B", 1, p => Leaf(p, 0, _ => { }));

        var nodes = HierarchyParser.Read(End(w), "Model");

        Assert.Equal(["A", "B"], nodes[0].Children.Select(n => n.Name));
        Assert.Single(nodes[2].Children);
    }

    [Theory]
    [InlineData("LcNwcLoaderPlugin:lcldstep", 185)]
    [InlineData("LcNwcLoaderPlugin:nwexportustn", 185)]
    [InlineData("nwexportustn", 185)]
    [InlineData("lcodpdbx0", 185)]
    [InlineData("LcNwcLoaderPlugin:lcldstep", null)]
    public void Read_ShortFinalLight_EndsAtTheLoaderName(string loader, int? assetClass)
    {
        var w = Begin(n: 2);
        Partition(w, "A", 0, _ => { }, lights: [p => PartitionLight(p, assetClass: assetClass, tailDoubles: 12)], loader: loader);
        Partition(w, "B", 1, p => Leaf(p, 0, _ => { }));

        var nodes = HierarchyParser.Read(End(w), "Model");

        Assert.Equal(["Model", "A", "B", "L"], nodes.Select(n => n.Name));
    }

    [Theory]
    [InlineData(12)]
    [InlineData(13)]
    public void Read_LightWithoutAssetBeforeAnotherLight_KeepsEitherLength(int tailDoubles)
    {
        var w = Begin(n: 2);
        int firstLight = 0;
        Partition(w, "A", 0, _ => { }, lights:
        [
            p =>
            {
                firstLight = p.Next;
                PartitionLight(p, tailDoubles: tailDoubles);
            },
            p => PartitionLight(p, assetClass: 185, tailDoubles: tailDoubles),
            p => p.Ref(firstLight),
        ]);
        Partition(w, "B", 0, _ => { });

        var nodes = HierarchyParser.Read(End(w), "Model");

        Assert.Equal(["Model", "A", "B"], nodes.Select(n => n.Name));
    }

    [Theory]
    [InlineData(28, 16)]
    [InlineData(28, 17)]
    [InlineData(29, 21)]
    [InlineData(29, 22)]
    public void Read_LongPartitionLights_EndAtTheNextLightOrMetadata(int lightClass, int tailDoubles)
    {
        var w = Begin(n: 2);
        int lightId = 0;
        void Long(LcGraphWriter p, int marker)
        {
            lightId = p.Next;
            PartitionLight(p, marker: marker, assetClass: 185, tailDoubles: tailDoubles, lightClass: lightClass);
        }

        Partition(w, "A", 1, p => Leaf(p, 0, _ => { }), lights:
        [
            p => PartitionLight(p, assetClass: 185, tailDoubles: 12),
            p => Long(p, 0),
            p => Long(p, 1),
            p => p.Ref(lightId),
            p => PartitionLight(p, tailDoubles: 12),
            p => Long(p, 1),
        ], loader: "LcNwcLoaderPlugin:lcldinv");
        Partition(w, "B", 0, _ => { });

        var nodes = HierarchyParser.Read(End(w), "Model");

        Assert.Equal(["Model", "A", "L", "B"], nodes.Select(n => n.Name));
    }

    [Theory]
    [InlineData(28, 15, 1, "class-28 light does not end after 16 or 17 values")]
    [InlineData(28, 18, 1, "class-28 light does not end after 16 or 17 values")]
    [InlineData(29, 20, 1, "class-29 light does not end after 21 or 22 values")]
    [InlineData(29, 23, 1, "class-29 light does not end after 21 or 22 values")]
    [InlineData(28, 16, 2, "class-28 light marker is not 0 or 1")]
    public void Read_InvalidLongPartitionLight_Throws(int lightClass, int tailDoubles, int marker, string rule)
    {
        var w = Partition(Begin(), "P", 0, _ => { }, lights:
        [
            p => PartitionLight(p, marker: marker, assetClass: 185, tailDoubles: tailDoubles, lightClass: lightClass),
            p => PartitionLight(p),
        ]);
        AssertRule(rule, End(w));
    }

    // The index and the first double look like a new class-182 asset, as in the class-27 case below.
    [Theory]
    [InlineData(28, 0)]
    [InlineData(28, 1)]
    [InlineData(29, 0)]
    [InlineData(29, 1)]
    public void Read_LongLightWithAmbiguousSharedAsset_ReadsTheSharedIndex(int lightClass, int marker)
    {
        int index = 0;
        var w = Partition(Begin(), "A", 0, _ => { }, lights:
        [
            p =>
            {
                p.New(lightClass);
                index = p.Next;
                p.Int(marker).Int(index).Double(BitConverter.Int64BitsToDouble(182));
                Doubles(p, lightClass == 28 ? 15 : 20);
            },
        ], loader: "lcodpdbx0");
        var table = new LcGraphWriter().Int(index + 1);
        for (int i = 0; i < index; i++) table.Null();
        table.New(185);
        table.Str("{}").Str(null).Int(0);

        var nodes = HierarchyParser.Read(End(w), "Model", sharedNodes: new SharedNodeTable(table.ToArray(), readTextures: false));

        Assert.Equal("A", Assert.Single(nodes[0].Children).Name);
    }

    [Fact]
    public void Read_LastNestedChild_BeforeAParentTrailerWithALongLight()
    {
        var w = Begin();
        Partition(w, "outer", 1, children => Partition(children, "inner", 0, _ => { }, shortTrailer: true),
            lights: [p => PartitionLight(p, assetClass: 185, tailDoubles: 16, lightClass: 28)], loader: "lcodpdbx0");

        var nodes = HierarchyParser.Read(End(w), "Model");

        Assert.Equal(["Model", "outer", "inner"], nodes.Select(n => n.Name));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Read_AmbiguousLightAsset_ConsumesExactlyTheDeclaredLights(bool inline)
    {
        int lightId = 0;
        void FirstLight(LcGraphWriter p)
        {
            lightId = p.New(27);
            p.Int(1);
            if (inline)
            {
                p.New(182);
                p.Str("").Str("").Int(0).Null();
                p.Int(0).Int(0).Int(0).Int(0); // GUID
                p.Int(0).Int(0).Int(0).Str("").Str("").Str("");
                // At the shared layout's boundary the last eight doubles look like references.
                double reference = BitConverter.Int64BitsToDouble(((long)lightId << 32) | 1);
                for (int i = 0; i < 13; i++) p.Double(i < 5 ? 0 : reference);
            }
            else
            {
                // The index and first double look like a new class-182 asset. An inline
                // interpretation consumes eight references and still sees a valid ninth.
                p.Int(p.Next).Double(BitConverter.Int64BitsToDouble(182));
                for (int i = 0; i < 12; i++) p.Double(0);
            }
        }

        var references = Enumerable.Repeat<Action<LcGraphWriter>>(p => p.Ref(lightId), 9);
        var w = Partition(Begin(), "A", 0, _ => { }, lights: [FirstLight, .. references]);
        int index = lightId + 1;
        var table = new LcGraphWriter().Int(index + 1);
        for (int i = 0; i < index; i++) table.Null();
        table.New(185);
        table.Str("{}").Str(null).Int(0);

        var nodes = HierarchyParser.Read(End(w), "Model", sharedNodes: new SharedNodeTable(table.ToArray(), readTextures: false));

        Assert.Equal("A", Assert.Single(nodes[0].Children).Name);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    public void Read_SharedPartitionLights_ResolvesEarlierLightObjects(int count)
    {
        var w = Begin(n: 2);
        int lightId = 0;
        Partition(w, "A", 0, _ => { }, lights:
        [
            p =>
            {
                lightId = p.Next;
                PartitionLight(p);
            },
        ]);
        Action<LcGraphWriter>[] references = Enumerable.Repeat<Action<LcGraphWriter>>(p => p.Ref(lightId), count).ToArray();
        Partition(w, "B", 1, p => Leaf(p, 0, _ => { }), lights: references);

        var nodes = HierarchyParser.Read(End(w), "Model");
        Assert.Equal(["Model", "A", "B", "L"], nodes.Select(node => node.Name));
        Assert.Same(nodes[2], nodes[3].Parent);
    }

    [Fact]
    public void Read_PartitionLightReferenceToOtherClass_Throws()
    {
        var w = Begin(n: 2);
        int partitionId = w.Next;
        Partition(w, "A", 0, _ => { });
        Partition(w, "B", 0, _ => { }, lights: [p => p.Ref(partitionId)]);

        AssertRule("back-reference to class 32, which this slot does not allow", End(w));
    }

    [Theory]
    [InlineData(0, null, "class-27 light marker is not 1")]
    [InlineData(1, 86, "class 86, which this slot does not allow")]
    public void Read_InvalidPartitionLight_Throws(int marker, int? assetClass, string rule)
    {
        var w = Partition(Begin(), "P", 0, _ => { }, lights: [p => PartitionLight(p, marker: marker, assetClass: assetClass)]);
        AssertRule(rule, End(w));
    }

    [Fact]
    public void Read_PartitionTrailerTagNot2_Throws()
        => AssertRule("partition trailer does not start with 2", End(Partition(Begin(), "P", 0, _ => { }, trailerTag: 3)));

    [Fact]
    public void Read_SharedPropertyTab_SharesRecords()
    {
        // two leaves of one group; the second back-references the first one's class-86 tab
        var w = Begin();
        Group(w, 2);
        int tab = 0;
        Leaf(w, 1, l =>
        {
            tab = l.Next;
            PropertyTab(l, 2);
        });
        Leaf(w, 1, l => l.Ref(tab));
        var nodes = HierarchyParser.Read(End(w), "Model");

        Assert.Equal(2, nodes[2].Properties.Count);
        Assert.All(Enumerable.Range(0, 2), i => Assert.Same(nodes[2].Properties[i], nodes[3].Properties[i]));
        Assert.Same(nodes[2].PropertyTabs[0], nodes[3].PropertyTabs[0]);
    }

    [Fact]
    public void Read_DoublingDag_ThrowsBeforeExpanding()
    {
        // G0 leaf; G1..G30 groups with children [new G(i-1), ref G(i-1)], so G30 expands to 2^31 - 1 nodes
        var w = Begin();
        var ids = new int[31];
        for (int i = 30; i >= 1; i--)
        {
            ids[i] = w.Next;
            Group(w, 2);
        }

        ids[0] = w.Next;
        Leaf(w, 0, _ => { });
        for (int i = 1; i <= 30; i++)
        {
            w.Ref(ids[i - 1]);
        }

        var bytes = End(w);

        Assert.Contains("8388608", Assert.Throws<InvalidDataException>(() => HierarchyParser.Read(bytes, "Model")).Message);
    }

    [Fact]
    public void Read_DoublingDagOverPropertyLeaf_ThrowsBeforeExpanding()
    {
        // G0 is a leaf with 129 properties; G1..G20 double it, so G20 holds 2^21 - 1 nodes (under the node cap) but 129 * 2^20 property copies
        var w = Begin();
        var ids = new int[21];
        for (int i = 20; i >= 1; i--)
        {
            ids[i] = w.Next;
            Group(w, 2);
        }

        ids[0] = w.Next;
        Leaf(w, 1, l => PropertyTab(l, 129));
        for (int i = 1; i <= 20; i++)
        {
            w.Ref(ids[i - 1]);
        }

        var (message, allocated) = ReadFailing(End(w));

        Assert.Contains("134217728 property references", message);
        Assert.InRange(allocated, 0, 16 << 20);
    }

    [Fact]
    public void Read_RepeatedPropertyTab_ThrowsBeforeCopying()
    {
        // one leaf references the same 12,000-item tab 11,200 times: 134,400,000 property references from about 235 KB
        var w = Begin();
        Group(w, 1);
        Leaf(w, 11_200, l =>
        {
            int tab = l.Next;
            PropertyTab(l, 12_000);
            for (int i = 1; i < 11_200; i++)
            {
                l.Ref(tab);
            }
        });

        var (message, allocated) = ReadFailing(End(w));

        Assert.Contains("134217728 property references", message);
        Assert.InRange(allocated, 0, 16 << 20);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void ReadLeafMaterials_SharedTabCountsEveryReference(int records)
    {
        var hierarchy = Begin();
        Group(hierarchy, 2);
        int tab = 0;
        Leaf(hierarchy, 1, w =>
        {
            tab = w.Next;
            PropertyTab(w, records);
        });
        Leaf(hierarchy, 1, w => w.Ref(tab));
        byte[] data = End(hierarchy);

        int limit = 2 * (records + 1);
        Assert.Equal<string?>([null, null, "", ""],
            HierarchyParser.ReadLeafMaterials(data, 0, () => null, limit, null, default).AsEnumerable());
        var error = Assert.Throws<InvalidDataException>(() =>
            HierarchyParser.ReadLeafMaterials(data, 0, () => null, limit - 1, null, default));
        Assert.Contains("property references", error.Message);
    }

    [Fact]
    public void ReadLeafMaterials_DiscardedStringStillRequiresValidUtf8()
    {
        const string value = "text value";
        byte[] data = GroupWithLeaf(1, w =>
        {
            w.New(86);
            w.Str("Tab");
            int key = Username(w, "Key", "lcKey");
            w.Int(0).Int(1);
            w.Ref(key).Int(4).Str(value);
        });
        data[data.AsSpan().IndexOf("text value"u8)] = 0xFF;

        var error = Assert.Throws<InvalidDataException>(() =>
            HierarchyParser.ReadLeafMaterials(data, 0, () => null, int.MaxValue, null, default));
        Assert.EndsWith(": string is not valid UTF-8", error.Message);
    }

    [Fact]
    public void Visit_RepeatedSubtreeWithoutProperties_ReadsIdentitiesAndKeepsNoTabs()
    {
        // G holds 16 leaves, each with a tab of an IFC GlobalId and a note; the root places G twice. Without properties the
        // callbacks get no tabs, the identities are still extracted, and no decoded tab stays with a node or its reader.
        const int leaves = 16;
        var guids = Enumerable.Range(0, leaves).Select(_ => Guid.NewGuid()).ToArray();
        var w = Begin();
        Group(w, 2);
        int shared = w.Next;
        Group(w, leaves);
        for (int i = 0; i < leaves; i++)
        {
            ElementLeaf(w, i + 1, 1, l => TabWithNotes(l, IfcOf(i), "note"));
        }

        w.Ref(shared);
        byte[] data = End(w);

        var occurrences = new List<(bool IsElement, string? Ifc, int Tabs)>();
        var stored = new List<HierarchyParser.Node>();
        HierarchyParser.Visit(data, "Model", includeProperties: false, guids, () => null, int.MaxValue, null,
            occurrence =>
            {
                occurrences.Add((occurrence.IsElement, occurrence.IfcGlobalId, occurrence.PropertyTabs.Count));
                stored.Add(occurrence.Stored);
            }, default);

        // root, the top group, G and the back-referenced G, then each leaf twice
        Assert.Equal(4 + 2 * leaves, occurrences.Count);
        Assert.All(occurrences, o => Assert.Equal(0, o.Tabs));
        Assert.Equal(Enumerable.Range(0, leaves).Select(IfcOf), occurrences.Where(o => o.IsElement).Select(o => o.Ifc));
        Assert.All(occurrences.Where(o => !o.IsElement), o => Assert.Null(o.Ifc));
        AssertKeepsNoDecodedTab(stored);
    }

    [Fact]
    public void Visit_SharedTabWithoutProperties_IsDecodedOnceAndKeptAsItsIdentities()
    {
        // One leaf holds a tab with an IFC GlobalId and a 1,000,000-character note and refers to it 31 more times; a second
        // leaf refers to it once. Every decoding of the tab allocates the 2,000,000 bytes of the note.
        var guids = new[] { Guid.NewGuid(), Guid.NewGuid() };
        int tab = 0;
        var w = Begin();
        Group(w, 2);
        ElementLeaf(w, 1, 32, l =>
        {
            tab = l.Next;
            TabWithNotes(l, IfcOf(0), new string('n', 1_000_000));
            for (int i = 1; i < 32; i++)
            {
                l.Ref(tab);
            }
        });
        ElementLeaf(w, 2, 1, l => l.Ref(tab));
        byte[] data = End(w);

        var ifc = new List<string?>();
        var stored = new List<HierarchyParser.Node>();
        long before = GC.GetAllocatedBytesForCurrentThread();
        HierarchyParser.Visit(data, "Model", includeProperties: false, guids, () => null, int.MaxValue, null,
            occurrence =>
            {
                ifc.Add(occurrence.IfcGlobalId);
                stored.Add(occurrence.Stored);
            }, default);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal([null, null, IfcOf(0), IfcOf(0)], ifc);
        Assert.InRange(allocated, 0, 3 << 20);
        AssertKeepsNoDecodedTab(stored);
        var last = stored[^1].StoredTabs![0];
        Assert.Equal(IfcOf(0), Assert.Single(last.Owner.ReadIdentityTab(last)!.Properties).Value);
    }

    // Leaves share tabs in different slot orders: the first IFC parameter wins, and source ids that differ give none.
    [Fact]
    public void Visit_SharedIdentityTabsWithoutProperties_GiveTheIdentitiesOfAnOrdinaryRead()
    {
        const string parameter = "LcRevitData_Element", parameterKey = "lcldrevit_parameter_-1019000";
        const string source = "lcatfconsumer_Element_tab", sourceKey = "lcatfconsumer_parameter_GlobalId";
        var guids = Enumerable.Range(0, 5).Select(_ => Guid.NewGuid()).ToArray();
        int plain = 0, first = 0, second = 0, sourceFirst = 0;
        var w = Begin();
        Group(w, 5);
        ElementLeaf(w, 1, 4, l =>
        {
            plain = OneRecordTab(l, "LcOther", "lcOther", IfcOf(9));
            first = OneRecordTab(l, parameter, parameterKey, IfcOf(1));
            second = OneRecordTab(l, parameter, parameterKey, IfcOf(2));
            sourceFirst = OneRecordTab(l, source, sourceKey, IfcOf(3));
        });
        ElementLeaf(w, 2, 4, l => l.Ref(second).Ref(first).Ref(sourceFirst).Ref(sourceFirst));
        ElementLeaf(w, 3, 2, l =>
        {
            OneRecordTab(l, parameter, parameterKey, "not an IFC GlobalId");
            l.Ref(first);
        });
        ElementLeaf(w, 4, 3, l =>
        {
            l.Ref(sourceFirst).Ref(plain);
            OneRecordTab(l, source, sourceKey, IfcOf(4));
        });
        ElementLeaf(w, 5, 2, l => l.Ref(plain).Ref(second));
        byte[] data = End(w);

        var expected = new (string?, string?)[]
        {
            (IfcOf(1), IfcOf(3)), (IfcOf(2), IfcOf(3)), (IfcGuid.ToIfcGuid(guids[2]), null), (IfcGuid.ToIfcGuid(guids[3]), null),
            (IfcOf(2), null),
        };
        var visited = new List<(string?, string?)>();
        HierarchyParser.Visit(data, "Model", includeProperties: false, guids, () => null, int.MaxValue, null,
            occurrence =>
            {
                if (occurrence.IsElement)
                {
                    visited.Add((occurrence.IfcGlobalId, occurrence.SourceIfcGlobalId));
                }
            }, default);

        Assert.Equal(expected, visited);
        Assert.Equal(expected, HierarchyParser.Read(data, "Model", guids: guids).Where(n => n.IsElement)
            .Select(n => (n.IfcGlobalId, n.SourceIfcGlobalId)));
    }

    private static string IfcOf(int index) => $"1aBcDeFgHiJkLmNoPqRs{index:00}";

    // With properties off, neither a node nor the object table of its reader may hold a decoded tab after the visit.
    private static void AssertKeepsNoDecodedTab(IEnumerable<HierarchyParser.Node> nodes)
    {
        var field = typeof(HierarchyParser.Parser).GetField("_reader", BindingFlags.NonPublic | BindingFlags.Instance)!;
        foreach (var node in nodes)
        {
            Assert.Null(node.Tabs);
            foreach (var tab in node.StoredTabs ?? [])
            {
                Assert.IsNotType<NwcPropertyTab>(((LcObjectReader)field.GetValue(tab.Owner)!).FindKept(tab.Id));
            }
        }
    }

    private static void ElementLeaf(LcGraphWriter w, int x, int attributeCount, Action<LcGraphWriter> attributes)
    {
        w.New(22);
        w.Str("L");
        Username(w, "L", "LcTestLeaf");
        w.Int(0).Int(x).Int(attributeCount);
        attributes(w);
    }

    // A class-86 tab that holds the element's IFC GlobalId and a note.
    private static void TabWithNotes(LcGraphWriter w, string ifc, string notes)
    {
        w.New(86);
        w.Str("T");
        Username(w, "T", "LcRevitData_Element");
        w.Int(0).Int(2);
        Username(w, "P", "lcldrevit_parameter_-1019000");
        w.Int(4).Str(ifc);
        Username(w, "N", "lcNotes");
        w.Int(4).Str(notes);
    }

    private static int OneRecordTab(LcGraphWriter w, string tab, string key, string value)
    {
        int id = w.New(86);
        w.Str("T");
        Username(w, "T", tab);
        w.Int(0).Int(1);
        Username(w, "P", key);
        w.Int(4).Str(value);
        return id;
    }

    [Fact]
    public void Read_EmptyTabReferencesCountTowardPropertyCap()
    {
        // G0 is a leaf whose 129 slots point to one empty tab; G1..G20 double it: 129 * 2^20 tab references, each copied into PropertyTabs
        var w = Begin();
        var ids = new int[21];
        for (int i = 20; i >= 1; i--)
        {
            ids[i] = w.Next;
            Group(w, 2);
        }

        ids[0] = w.Next;
        Leaf(w, 129, l =>
        {
            int tab = l.Next;
            PropertyTab(l, 0);
            for (int i = 1; i < 129; i++)
            {
                l.Ref(tab);
            }
        });
        for (int i = 1; i <= 20; i++)
        {
            w.Ref(ids[i - 1]);
        }

        var (message, allocated) = ReadFailing(End(w));

        Assert.Contains("134217728 property references", message);
        Assert.InRange(allocated, 0, 16 << 20);
    }

    [Fact]
    public void Read_NestedChildCountsNearTheRemainingBytes_AllocatesOnlyWhatIsRead()
    {
        // 300 nested groups each declare 131,072 children, which 1 MiB of trailing bytes makes plausible; presized arrays would take 1 MiB per level
        const int declared = 131_072;
        var w = Begin();
        for (int i = 0; i < 300; i++)
        {
            Group(w, declared);
        }

        var (message, allocated) = ReadFailing([.. w.ToArray(), .. new byte[declared * 8]]);

        Assert.Contains("nesting deeper than 256", message);
        Assert.InRange(allocated, 0, 16 << 20);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Open_ImplicitRootWithoutPropertyCounts_KeepsConsecutivePartitions(bool emptyToc)
    {
        var w = new LcGraphWriter();
        w.ImplicitRoot();
        w.Int(2);
        Partition(w, "First", 1, children => Leaf(children, 1, leaf => PropertyTab(leaf, 1)));
        Partition(w, "Second", 0, _ => { });

        using var file = new MemoryStream(SyntheticNwcFile.Build(End(w), null, [], [],
            partitionProps: emptyToc ? [] : null));
        var root = NwcDocument.Open(file).RootNode!;

        Assert.Equal(["First", "Second"], root.Children.Select(node => node.Name));
        Assert.Single(Assert.Single(root.Children[0].Children).Properties);
    }

    [Fact]
    public void Read_RegularPropertyCountsTakePrecedenceWhenHeaderMatchesLegacyPrefix()
    {
        int[] counts = [2, 101, 32, .. new int[97]];
        int total = counts.Sum();
        var w = Begin(k: counts.Length, roots: counts);
        Partition(w, "Modern", 1, children => Leaf(children, total, leaf =>
        {
            for (int i = 0; i < total; i++) leaf.Null();
        }));
        var streams = counts.Select(count =>
        {
            var props = new LcGraphWriter();
            for (int i = 0; i < count; i++) PropertyTab(props, 1);
            return props.ToArray();
        }).ToArray();

        var leaf = HierarchyParser.Read(End(w), "Model", partitionProps: () => streams)[2];

        Assert.Equal(total, leaf.Properties.Count);
    }

    [Fact]
    public void Read_InlineLegacyAsset_KeepsFollowingNodeProperty()
    {
        var leaf = HierarchyParser.Read(InlineLegacyAsset(type16Value: 0), "Model")[2];

        Assert.Single(leaf.Properties);
    }

    [Fact]
    public void Read_InlineLegacyAsset_RejectsNonzeroType16Value()
    {
        var error = Assert.Throws<InvalidDataException>(() => HierarchyParser.Read(InlineLegacyAsset(type16Value: 1), "Model"));

        Assert.Contains("nonzero class-182 property type 16 value", error.Message);
    }

    [Fact]
    public void Read_NullAssetConnection_IdentifiesRequiredSlot()
    {
        var bytes = GroupWithLeaf(2, w =>
        {
            w.New(200);
            w.Str("appearance").Int(0).Int(0);
            w.New(182);
            w.Str("library").Str("material").Int(1);
            w.Int(11).Int(0).Str("bitmap").Int(1).Int(1).Int(1).Null();
            PropertyTab(w, 1);
        });

        AssertRule("null pointer in class-182 property connection", bytes);
    }

    private static byte[] InlineLegacyAsset(int type16Value)
    {
        return GroupWithLeaf(2, w =>
        {
            w.New(200);
            w.Str("appearance").Int(0).Int(0);
            w.New(182);
            w.Str("library").Str("material").Int(2);
            w.Int(16).Int(0).Str("optional-id").Int(1).Int(1).Int(0).Int(type16Value);
            w.Int(12).Int(0).Str("image").Int(1).Int(1).Int(0).Str("map.png");
            w.Null();
            w.Int(0).Int(0).Int(0).Int(0); // GUID
            w.Int(0).Int(0).Int(0).Str("identifier").Str("").Str("description");
            PropertyTab(w, 1);
        });
    }

    [Fact]
    public void Read_ShortDwgTrailer_LeavesFollowingPartitionPointer()
    {
        var w = Begin(n: 2);
        Partition(w, "First", 0, _ => { }, shortTrailer: true);
        Partition(w, "Second", 0, _ => { });

        var nodes = HierarchyParser.Read(End(w), "Model");

        Assert.Equal(["First", "Second"], nodes.Skip(1).Select(node => node.Name));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void Read_DwgTrailer_LeavesFollowingPartitionBackReference(bool current, bool shortTrailer)
    {
        var w = Begin(n: current ? 2 : 3);
        int first = w.Next;
        Partition(w, "First", 0, _ => { }, shortTrailer: current && shortTrailer);
        if (!current)
        {
            Partition(w, "Second", 0, _ => { }, shortTrailer: shortTrailer);
        }
        w.Ref(first);

        var nodes = HierarchyParser.Read(End(w), "Model");

        string[] names = current ? ["First", "First"] : ["First", "Second", "First"];
        Assert.Equal(names, nodes.Skip(1).Select(node => node.Name));
    }

    [Fact]
    public void Read_ShortDwgTrailer_LeavesFinalHierarchyMarker()
    {
        var w = Begin();
        Partition(w, "Last", 0, _ => { }, shortTrailer: true);

        var nodes = HierarchyParser.Read(End(w), "Model");

        Assert.Equal("Last", nodes[1].Name);
    }

    [Fact]
    public void Read_ShortDwgTrailer_RejectsTruncatedFollowingPointer()
    {
        var w = Begin(n: 2);
        Partition(w, "First", 0, _ => { }, shortTrailer: true);
        int nextId = w.Next;
        w.Int(nextId);

        AssertRule("i32 passes the end of the data", w.ToArray(padTo8: false));
    }

    // [k = 1][roots ?? 0][root 100][n = 1], then the top-level partition node (docs/format-notes.md §2.2): an empty string + a class-53
    // body named "P" with no attributes and no children + its trailer.
    internal static byte[] PartitionHierarchy(int[]? roots = null) => End(Partition(Begin(roots: roots), "P", 0, _ => { }));

    // [k = 1][0][root 100][n = 1], a partition whose preorder is 1 partition, 2 leaf, 3 group, 4-7 leaves: F1's fragments name 2 and 7.
    internal static byte[] PartitionHierarchyForF1() => End(Partition(Begin(), "P", 2, w =>
    {
        Leaf(w, 0, _ => { });
        Group(w, 4);
        for (int i = 0; i < 4; i++)
        {
            Leaf(w, 0, _ => { });
        }
    }));

    // A class-32 node named after its source file: an empty string, a class-53 body without attributes whose childCount children
    // the callback writes, then the trailer.
    internal static LcGraphWriter Partition(LcGraphWriter w, string name, int childCount, Action<LcGraphWriter> children,
        int trailerTag = 2, Action<LcGraphWriter>[]? lights = null, bool shortTrailer = false, int trailerFlags = 1, int trailerWord = 0,
        string? loader = null)
    {
        w.New(32);
        w.Str("");
        w.Str(name);
        Username(w, "File", "LcOaPartition");
        w.Int(0).Int(0).Int(0).Int(childCount);
        children(w);

        w.Int(trailerTag).Int(lights?.Length ?? 0);
        foreach (var light in lights ?? [])
        {
            light(w);
        }

        w.Double(0).Double(0).Double(0).Int(0);
        w.Str(loader ?? (shortTrailer ? "lcodpdbx0" : "Loader")).Int(448).Int(0).Int(1);
        w.Double(0).Double(0).Double(1).Double(0).Double(1).Double(0);
        w.Int(0).Str(null).Int(1).Str("dir/" + name);
        w.Double(0).Double(1).Double(double.Epsilon);
        w.Double(10).Double(20).Double(30).Double(40);
        return shortTrailer ? w.Int(0) : w.Int(trailerFlags).Int(trailerWord);
    }

    private static void PartitionLight(LcGraphWriter w, int marker = 1, int selector = 0, int? assetClass = null, int tailDoubles = 13,
        int lightClass = 27)
    {
        w.New(lightClass);
        w.Int(marker);
        if (assetClass is int classId)
        {
            w.New(classId);
            w.Str("{}").Str(null).Int(0);
        }
        else
        {
            w.Int(selector);
        }

        Doubles(w, tailDoubles);
    }

    // A group whose one leaf holds a three-item class-86 tab.
    internal static byte[] PropertyLeafHierarchy() => GroupWithLeaf(1, w => PropertyTab(w, 3));

    internal static byte[] TransformLeafHierarchy() => GroupWithLeaf(1, w =>
    {
        double h = Math.Sqrt(0.5);
        w.New(41);
        w.Str("Transform");
        w.Int(0).Int(0); // x, flags
        w.Double(10).Double(20).Double(30); // tx, ty, tz
        w.Double(0).Double(0).Double(h).Double(h); // qx, qy, qz, qw
    });

    // [k][roots, else k zeros][root 100][n]; the n top-level objects follow.
    internal static LcGraphWriter Begin(int k = 1, int n = 1, int[]? roots = null)
    {
        var w = new LcGraphWriter();
        w.Int(k);
        foreach (int count in roots ?? new int[k])
        {
            w.Int(count);
        }

        w.ImplicitRoot();
        w.Int(n);
        return w;
    }

    // The tail [1] and the zero pad to a multiple of 8.
    internal static byte[] End(LcGraphWriter w) => w.Int(1).ToArray();

    private static void AssertRule(string rule, byte[] bytes, IReadOnlyList<Guid>? guids = null)
    {
        var ex = Assert.Throws<InvalidDataException>(() => HierarchyParser.Read(bytes, "Model", guids: guids));
        Assert.StartsWith("LcOpNwdLogicalHierarchy at byte ", ex.Message);
        Assert.EndsWith(": " + rule, ex.Message);
    }

    // The read's error message and the bytes it allocated on this thread.
    private static (string Message, long Allocated) ReadFailing(byte[] bytes)
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        var ex = Assert.Throws<InvalidDataException>(() => HierarchyParser.Read(bytes, "Model"));
        return (ex.Message, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    // New class-86 tab "T" whose count items each back-reference its username as the key and carry no value: 12 bytes per item.
    internal static void PropertyTab(LcGraphWriter w, int count)
    {
        w.New(86);
        w.Str("T");
        int key = Username(w, "K", "lcK");
        w.Int(0).Int(count);
        for (int i = 0; i < count; i++)
        {
            w.Ref(key).Int(0);
        }
    }

    internal static int Username(LcGraphWriter w, string? name, string? internalName)
    {
        int id = w.New(52);
        w.Str(name).Str(internalName);
        return id;
    }

    private static void PublishAttribute(LcGraphWriter w, bool hasUsername)
    {
        w.New(92);
        w.Str(null);
        if (hasUsername)
        {
            Username(w, "Publish", "LcOaExPublishAttribute");
        }
        else
        {
            w.Null();
        }
        w.Int(0).Int(0x60);
        w.Str("Title").Str("").Str("Author").Str("Publisher");
        w.Long(1_000_000_000).Long(0);
        w.Str("Audience").Str("Copyright").Str("Tags").Str("");
    }

    // New group "G" with no attributes; its childCount children follow.
    internal static void Group(LcGraphWriter w, int childCount)
    {
        w.New(53);
        w.Str("G");
        Username(w, "G", "LcTestGroup");
        w.Int(0).Int(0).Int(0).Int(childCount);
    }

    internal static void Leaf(LcGraphWriter w, int attributeCount, Action<LcGraphWriter> attributes)
    {
        w.New(22);
        w.Str("L");
        Username(w, "L", "LcTestLeaf");
        w.Int(0).Int(0).Int(attributeCount);
        attributes(w);
    }

    private static void LeafWithX(LcGraphWriter w, int x)
    {
        w.New(22);
        w.Str("L");
        Username(w, "L", "LcTestLeaf");
        w.Int(0).Int(x).Int(0);
    }

    // Top-level group G with one child: a leaf holding the attributes.
    private static byte[] GroupWithLeaf(int attributeCount, Action<LcGraphWriter> attributes, int k = 1)
    {
        var w = Begin(k);
        Group(w, 1);
        Leaf(w, attributeCount, attributes);
        return End(w);
    }

    private static void Doubles(LcGraphWriter w, int count)
    {
        for (int i = 0; i < count; i++)
        {
            w.Double(i + 1);
        }
    }

    // Class 79 with one item: "a", "b", a null item pointer, one point.
    private static void Hyperlinks(LcGraphWriter w)
    {
        w.New(79);
        w.Str("h").Int(0).Int(0).Int(1);
        w.Str("a").Str("b").Null().Int(1);
        Doubles(w, 3);
    }

    // Class 200 with a new class-185 extra holding one embedded item: length 3, payload bytes 01 02 03, then the pad byte (payload's top byte).
    private static void Extra(LcGraphWriter w, int itemFlag = 1, int payload = 0x00030201, long length = 3)
    {
        w.New(200);
        w.Str("j").Int(0).Int(0);
        w.New(185);
        w.Str("j").Str("i").Int(1);
        w.Str("s").Int(itemFlag).Str("t");
        w.Str("u").Long(length).Int(payload);
    }

    private static byte[] Defective(string defect) => defect switch
    {
        "trailingIntIn79" => GroupWithLeaf(1, w =>
        {
            Hyperlinks(w);
            w.Int(7);
        }),
        "payloadPad185" => GroupWithLeaf(1, w => Extra(w, payload: 0x01030201)),
        "itemFlag185" => GroupWithLeaf(1, w => Extra(w, itemFlag: 2)),
        "lengthNegative185" => GroupWithLeaf(1, w => Extra(w, length: -1)),
        "payloadPastEnd185" => GroupWithLeaf(1, w => Extra(w, length: 1000)),
        "valueType99" => GroupWithLeaf(1, w =>
        {
            w.New(86);
            w.Str("T");
            Username(w, "T", "lcT");
            w.Int(0).Int(1);
            Username(w, "K", "lcK");
            w.Int(99).Int(0);
        }),
        "topLevelLeaf" => End(LeafAtTopLevel()),
        "extra200NullWithFlags" => GroupWithLeaf(1, w =>
        {
            w.New(200);
            w.Str("j").Int(1).Int(0).Null();
        }),
        "extra200UnknownAsset" => GroupWithLeaf(1, w =>
        {
            w.New(200);
            w.Str("j").Int(0).Int(0).Ref(999);
        }),
        _ => throw new ArgumentOutOfRangeException(nameof(defect)),
    };

    private static LcGraphWriter LeafAtTopLevel()
    {
        var w = Begin();
        Leaf(w, 0, _ => { });
        return w;
    }

    [Fact]
    public void Read_TransformClass41_DecodesTranslationAndRotation()
    {
        double h = Math.Sqrt(0.5);
        var nodes = HierarchyParser.Read(TransformLeafHierarchy(), "Model");
        var leaf = nodes[2];
        Assert.NotNull(leaf.Transform);
        Assert.Equal(new Vector3d(10, 20, 30), leaf.Transform.Translation);
        Assert.True(leaf.Transform.Rotation.IsNormalized());
        Assert.Equal(0, leaf.Transform.Rotation.X, 10);
        Assert.Equal(0, leaf.Transform.Rotation.Y, 10);
        Assert.Equal(h, leaf.Transform.Rotation.Z, 10);
        Assert.Equal(h, leaf.Transform.Rotation.W, 10);
        Assert.Equal(1.0, leaf.Transform.Scale);
    }

    [Fact]
    public void Read_DwgTranslationWithUsername_KeepsTranslationAndFollowingProperty()
    {
        byte[] bytes = GroupWithLeaf(2, w =>
        {
            w.New(40);
            w.Str(null);
            Username(w, "Transform", "LcOpDwgInsertTransform");
            w.Int(131072).Double(2).Double(3).Double(4);
            PropertyTab(w, 1);
        });

        var leaf = HierarchyParser.Read(bytes, "Model")[2];
        Assert.Equal(new Vector3d(2, 3, 4), leaf.Transform!.Translation);
        Assert.Single(leaf.Properties);
    }

    [Fact]
    public void Read_MatrixClass39_DecodesAffineTransformAndScale()
    {
        byte[] bytes = GroupWithLeaf(1, w =>
        {
            w.New(39);
            w.Str("Matrix");
            w.Int(0).Int(0); // x, flags
            // 3x3 matrix with reflection across X and scaled by 2
            w.Double(-2).Double(0).Double(0);
            w.Double(0).Double(2).Double(0);
            w.Double(0).Double(0).Double(2);
            // translation
            w.Double(100).Double(200).Double(300);
            // reverses = 1 -> negative scale
            w.Int(1);
        });

        var nodes = HierarchyParser.Read(bytes, "Model");
        var leaf = nodes[2];
        Assert.NotNull(leaf.Transform);
        Assert.Equal(new Vector3d(100, 200, 300), leaf.Transform.Translation);
        Assert.Equal(-2.0, leaf.Transform.Scale);
        Assert.True(leaf.Transform.Rotation.IsNormalized());

        // Verify roundtrip to 4x4 matrix: ONLY X is reflected (-2), Y (+2) and Z (+2) are NOT inverted!
        double[] m = leaf.Transform.ToMatrix4x4();
        Assert.Equal(-2.0, m[0], 6);
        Assert.Equal(0.0, m[1], 6);
        Assert.Equal(0.0, m[2], 6);

        Assert.Equal(0.0, m[4], 6);
        Assert.Equal(2.0, m[5], 6);
        Assert.Equal(0.0, m[6], 6);

        Assert.Equal(0.0, m[8], 6);
        Assert.Equal(0.0, m[9], 6);
        Assert.Equal(2.0, m[10], 6);

        Assert.Equal(100.0, m[12], 6);
        Assert.Equal(200.0, m[13], 6);
        Assert.Equal(300.0, m[14], 6);
    }

    [Fact]
    public void Read_DwgMatrixWithUsername_KeepsTransformAndFollowingProperty()
    {
        byte[] bytes = GroupWithLeaf(2, w =>
        {
            w.New(39);
            w.Str(null);
            int username = Username(w, "Transform", "LcOpDwgInsertTransform");
            w.Int(131072);
            w.Double(1000).Double(0).Double(0);
            w.Double(0).Double(1000).Double(0);
            w.Double(0).Double(0).Double(1000);
            w.Double(0).Double(0).Double(0);
            w.Int(0);
            w.New(86);
            w.Str("Details");
            w.Ref(username).Int(0).Int(1);
            Username(w, "Layer", "LcLayer");
            w.Int(4).Str("Piping");
        });

        var leaf = HierarchyParser.Read(bytes, "Model")[2];

        Assert.NotNull(leaf.Transform);
        Assert.Equal(1000, leaf.Transform.Scale);
        Assert.Equal(Vector3d.Zero, leaf.Transform.Translation);
        var property = Assert.Single(leaf.Properties);
        Assert.Equal(("Details", "Layer", "Piping"), (property.Class, property.Name, property.Value));
    }

    [Fact]
    public void Read_MatrixClass39_NonUniformScale_PreservesExactMatrix()
    {
        byte[] bytes = GroupWithLeaf(1, w =>
        {
            w.New(39);
            w.Str("Matrix");
            w.Int(0).Int(0); // x, flags
            // Non-uniform diagonal scale: sx=2, sy=3, sz=4
            w.Double(2).Double(0).Double(0);
            w.Double(0).Double(3).Double(0);
            w.Double(0).Double(0).Double(4);
            // translation
            w.Double(10).Double(20).Double(30);
            w.Int(0);
        });

        var nodes = HierarchyParser.Read(bytes, "Model");
        var leaf = nodes[2];
        Assert.NotNull(leaf.Transform);
        Assert.False(leaf.Transform.IsUniform);
        Assert.NotNull(leaf.Transform.Matrix);

        double[] m = leaf.Transform.ToMatrix4x4();
        Assert.Equal(2.0, m[0], 6);
        Assert.Equal(0.0, m[1], 6);
        Assert.Equal(0.0, m[2], 6);

        Assert.Equal(0.0, m[4], 6);
        Assert.Equal(3.0, m[5], 6);
        Assert.Equal(0.0, m[6], 6);

        Assert.Equal(0.0, m[8], 6);
        Assert.Equal(0.0, m[9], 6);
        Assert.Equal(4.0, m[10], 6);

        Assert.Equal(10.0, m[12], 6);
        Assert.Equal(20.0, m[13], 6);
        Assert.Equal(30.0, m[14], 6);
    }

    [Fact]
    public void Read_MatrixClass39_SmallUniformScale_PreservesScale()
    {
        byte[] bytes = GroupWithLeaf(1, w =>
        {
            w.New(39);
            w.Str("Matrix");
            w.Int(0).Int(0);
            w.Double(1e-10).Double(0).Double(0);
            w.Double(0).Double(1e-10).Double(0);
            w.Double(0).Double(0).Double(1e-10);
            w.Double(0).Double(0).Double(0);
            w.Int(0);
        });

        var nodes = HierarchyParser.Read(bytes, "Model");
        var leaf = nodes[2];
        Assert.NotNull(leaf.Transform);
        Assert.True(leaf.Transform.IsUniform);
        Assert.Equal(1e-10, leaf.Transform.Scale, 15);

        double[] m = leaf.Transform.ToMatrix4x4();
        Assert.Equal(1e-10, m[0], 15);
        Assert.Equal(1e-10, m[5], 15);
        Assert.Equal(1e-10, m[10], 15);
    }

    [Fact]
    public void Read_MatrixClass39_ZeroScale_PreservesZeroMatrix()
    {
        byte[] bytes = GroupWithLeaf(1, w =>
        {
            w.New(39);
            w.Str("Matrix");
            w.Int(0).Int(0);
            w.Double(0).Double(0).Double(0);
            w.Double(0).Double(0).Double(0);
            w.Double(0).Double(0).Double(0);
            w.Double(5).Double(6).Double(7);
            w.Int(0);
        });

        var nodes = HierarchyParser.Read(bytes, "Model");
        var leaf = nodes[2];
        Assert.NotNull(leaf.Transform);
        Assert.Equal(0.0, leaf.Transform.Scale);

        double[] m = leaf.Transform.ToMatrix4x4();
        Assert.Equal(0.0, m[0]);
        Assert.Equal(0.0, m[5]);
        Assert.Equal(0.0, m[10]);
        Assert.Equal(5.0, m[12]);
        Assert.Equal(6.0, m[13]);
        Assert.Equal(7.0, m[14]);
    }

    [Theory]
    [InlineData("mirror", new double[] { -2, 0, 0, 0, 2, 0, 0, 0, 2, 0, 0, 0 }, 1, -2.0, new double[] { -2, 2, 2 })]
    [InlineData("column-major Z+90", new double[] { 0, 1, 0, -1, 0, 0, 0, 0, 1, 0, 0, 0 }, 0, 1.0, new double[] { 0, 0, 1 })]
    [InlineData("zero scale", new double[] { 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, 0, 0.0, new double[] { 0, 0, 0 })]
    [InlineData("small uniform scale", new double[] { 1e-10, 0, 0, 0, 1e-10, 0, 0, 0, 1e-10, 0, 0, 0 }, 0, 1e-10, new double[] { 1e-10, 1e-10, 1e-10 })]
    [InlineData("non-uniform scale", new double[] { 2, 0, 0, 0, 3, 0, 0, 0, 4, 0, 0, 0 }, 0, 1.0, new double[] { 2, 3, 4 })]
    public void Read_MatrixClass39_ProbesMatrixScenarios(string name, double[] values, int reverses, double expectedScale, double[] expectedDiag)
    {
        byte[] bytes = GroupWithLeaf(1, w =>
        {
            w.New(39);
            w.Str("Matrix");
            w.Int(0).Int(0);
            foreach (double v in values)
            {
                w.Double(v);
            }
            w.Int(reverses);
        });

        var nodes = HierarchyParser.Read(bytes, "Model");
        var t = nodes[2].Transform;
        Assert.NotNull(t);
        Assert.Equal(expectedScale, t.Scale, 12);

        double[] m = t.ToMatrix4x4();
        Assert.Equal(expectedDiag[0], m[0], 6);
        Assert.Equal(expectedDiag[1], m[5], 6);
        Assert.Equal(expectedDiag[2], m[10], 6);

        if (name == "column-major Z+90")
        {
            Assert.True(Math.Abs(m[1] - 1.0) < 1e-12);
        }
    }
}
