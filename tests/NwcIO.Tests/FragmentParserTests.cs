using NwcIO.Internal.Parsing;
using NwcIO.Model;
using Xunit;

namespace NwcIO.Tests;

public class FragmentParserTests
{
    // Streaming must read every stream of this class as the table does, and reject it with the same error.
    private static Fragment[] Read(byte[] data, SharedNodeTable? sharedNodes = null, bool readTextures = false, int? formatVersion = null)
    {
        Fragment[] table;
        try
        {
            table = FragmentParser.Read(data, sharedNodes, readTextures, formatVersion: formatVersion);
        }
        catch (InvalidDataException expected)
        {
            var error = Assert.Throws<InvalidDataException>(() => FragmentParser.Check(data, sharedNodes, readTextures, formatVersion));
            Assert.Equal(expected.Message, error.Message);
            throw;
        }

        bool legacyTrailers = FragmentParser.Check(data, sharedNodes, readTextures, formatVersion);
        var replay = FragmentParser.Replay(data, sharedNodes, readTextures, formatVersion, legacyTrailers);
        for (int pass = 0; pass < 2; pass++)
        {
            Assert.Equal(table.Select(f => f.Matrix), replay.Select(f => f.Matrix));
            Assert.Equal(table.Select(f => f with { Matrix = null }), replay.Select(f => f with { Matrix = null }));
        }

        return table;
    }

    // Each fragment after the first four repeats a pose, a material or an appearance that was written before others.
    [Fact]
    public void Read_BackReferencesToEveryClass_ReturnTheirOwnValues()
    {
        var w = new LcGraphWriter().Int(8);
        int[] poses = new int[4], appearances = new int[4], materials = new int[4], assets = new int[4], boxes = new int[4];
        for (int k = 0; k < 8; k++)
        {
            int source = k < 4 ? k : 7 - k;
            w.New(13);
            w.Double(1).Int(2).Int(4).Int(0).Int(k);
            if (k >= 4)
            {
                w.Ref(poses[source]);
            }
            else
            {
                poses[k] = w.New(14 + k);
                if (k == 3)
                {
                    w.Float(2).Float(0).Float(0).Float(0).Float(0).Float(3).Float(0).Float(0).Float(0).Float(0).Float(4).Float(0).Float(1);
                }

                w.Double(k).Double(10 + k).Double(20 + k);
                if (k is 1 or 2) w.Double(0).Double(0).Double(k).Double(1);
                if (k == 2) w.Double(-2);
            }

            if (k is 6 or 7)
            {
                w.Ref(appearances[source]);
            }
            else
            {
                int id = w.New(55);
                w.Int(33);
                if (k >= 4)
                {
                    w.Ref(materials[source]);
                    w.Ref(assets[source]);
                }
                else
                {
                    appearances[k] = id;
                    materials[k] = w.New(54);
                    for (int i = 0; i < 14; i++) w.Float((k + 1) / 8f);
                    assets[k] = w.New(185);
                    w.Str(MaterialJson($"{k}.png")).Str(null).Int(0);
                }
            }

            if (k >= 4)
            {
                w.Ref(boxes[source]);
            }
            else
            {
                boxes[k] = w.New(93);
                w.Float(0).Float(0).Float(0).Float(k + 1).Float(1).Float(1).Double(0).Double(0).Double(0).Float(0).Int(7).Int(k + 1);
            }
        }

        var fragments = Read(w.ToArray(), readTextures: true);

        for (int k = 0; k < 8; k++)
        {
            int source = k < 4 ? k : 7 - k;
            var f = fragments[k];
            Assert.Equal((k, source + 1, new Vector3d(source, 10 + source, 20 + source)), (f.Seq, f.Record, f.Translation));
            Assert.Equal((source is 1 or 2 ? source : 0, source == 2 ? -2 : 1, source + 1), (f.Rotation.Z, f.Scale, f.Bounds.Max.X));
            Assert.Equal(source == 3 ? 3 : null, f.Matrix?[5]);
            Assert.Equal(new FragmentLook((source + 1) / 8f, (source + 1) / 8f, (source + 1) / 8f, (source + 1) / 8f, $"{source}.png"), f.Look);
        }
    }

    // Some writers insert one zero word between the count and the first fragment.
    [Fact]
    public void Read_ZeroWordAfterTheCount_ReadsTheFragment()
    {
        var w = new LcGraphWriter().Int(1).Int(0);
        w.New(13);
        w.Double(1).Int(2).Int(4).Int(0).Int(7);
        w.New(14);
        w.Double(1).Double(2).Double(3);
        w.New(55);
        w.Int(0);
        w.New(93);
        w.Float(0).Float(0).Float(0).Float(1).Float(1).Float(1).Double(0).Double(0).Double(0).Float(0).Int(7).Int(3);

        var fragment = Assert.Single(Read(w.ToArray()));
        Assert.Equal((7, 3, new Vector3d(1, 2, 3)), (fragment.Seq, fragment.Record, fragment.Translation));
    }

    [Theory]
    [InlineData(100, "back-reference to unfinished object 100")] // the fragment that holds the slot
    [InlineData(101, "back-reference to unknown id 101")]
    [InlineData(99, "back-reference to unknown id 99")]
    public void Read_BackReferenceToAnObjectWithoutABody_Throws(int id, string rule)
    {
        var w = new LcGraphWriter().Int(1);
        w.New(13);
        w.Double(1).Int(2).Int(4).Int(0).Int(2).Ref(id);
        for (int i = 0; i < 10; i++) w.Int(0);
        AssertRule(rule, w.ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ObjectReader_ReadsRereadableBodiesAgainAndKeepsEqualBodiesOnce(bool compact)
    {
        var w = new LcGraphWriter();
        int first = w.New(14);
        w.Int(5);
        int second = w.New(55);
        w.Int(6);
        w.New(55);
        w.Int(6);
        w.Ref(first).Ref(second).Ref(second + 1);
        var reader = new LcObjectReader(w.ToArray(), "Test", rereadableClasses: compact ? [14] : null);

        object body = Next(reader)!, a = Next(reader)!, b = Next(reader)!;
        object again = Next(reader)!;

        Assert.Equal("5", again);
        Assert.Equal(compact, !ReferenceEquals(body, again));
        Assert.Same(a, Next(reader));
        Assert.Same(compact ? a : b, Next(reader));
        reader.ReadEnd();
    }

    // Class 86 holds a new class-52 object, so the second read must accept ids that were already taken. Later references must not
    // read the body again: a stream can hold very many of them.
    [Fact]
    public void ObjectReader_ReadsAReferencedBodyOnceMoreWithTheSameIds()
    {
        var w = new LcGraphWriter();
        int tab = w.New(86);
        int name = w.New(52);
        w.Str("N").Ref(name);
        int last = w.New(52);
        w.Str("L").Ref(tab).Ref(tab).Ref(name).New(52);
        w.Str("After");
        var reader = new LcObjectReader(w.ToArray(), "Test", rereadableClasses: [52, 86], keepReferenced: true);
        string expected = $"{tab}({name}N,{name}N)";
        int tabReads = 0, tabPosition = 0;

        Assert.Equal(expected, Read(0));
        Assert.Equal($"{last}L", Read(0));
        object again = Read(0);
        Assert.Equal(expected, again);
        Assert.Same(again, Read(0));
        Assert.Equal(2, tabReads);
        Assert.Equal($"{name}N", Read(0));
        Assert.Equal($"{last + 1}After", Read(0));
        int position = reader.Position, next = reader.Next;
        Assert.Equal(expected, reader.ReadAgain(tab, tabPosition, Read));
        Assert.Equal((position, next), (reader.Position, reader.Next));

        object Read(int classId)
        {
            int id = reader.Next - 1;
            if (classId == 86)
            {
                tabReads++;
                tabPosition = reader.Position;
            }

            return classId switch
            {
                0 => reader.ReadPointer([52, 86], Read)!,
                52 => $"{id}{reader.ReadString()}",
                _ => $"{id}({reader.ReadPointer([52], Read)},{reader.ReadPointer([52], Read)})",
            };
        }
    }

    // The partition lights are read by trial, so an abandoned attempt must not leave its bodies behind.
    [Fact]
    public void ObjectReader_RestoreReleasesTheBodiesReadSinceTheCheckpoint()
    {
        var w = new LcGraphWriter();
        int name = w.New(14);
        w.Int(5);
        int body = w.New(55);
        w.Int(6).Ref(name).Ref(body);
        var reader = new LcObjectReader(w.ToArray(), "Test", rereadableClasses: [14], keepReferenced: true);
        Assert.Equal("5", Next(reader));
        var start = reader.Save();
        var abandoned = Enumerable.Range(0, 100).Select(_ => Attempt()).ToList();
        GC.Collect();
        Assert.DoesNotContain(abandoned, b => b.IsAlive);

        // The name was first referenced by an abandoned attempt and is older than the checkpoint, so it stays.
        object kept = Next(reader)!;
        Assert.Equal("6", kept);
        Assert.Equal("5", Next(reader));
        Assert.Same(kept, Next(reader));
        reader.ReadEnd();

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        WeakReference Attempt()
        {
            var read = new WeakReference(Next(reader));
            Assert.Equal("5", Next(reader));
            reader.Restore(start);
            return read;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ObjectReader_RestoresAcrossPagesAndResolvesEarlierAndLaterReferences(bool compact)
    {
        var w = new LcGraphWriter();
        int first = w.New(14);
        w.Int(1);
        for (int i = 1; i < 5000; i++)
        {
            w.New(14);
            w.Int(i % 10);
        }

        w.Ref(first).Ref(first + 4999);
        var reader = new LcObjectReader(w.ToArray(), "Test", rereadableClasses: compact ? [14] : null);
        Assert.Equal("1", Next(reader));
        var checkpoint = reader.Save();
        for (int i = 1; i < 5000; i++) Next(reader);
        reader.Restore(checkpoint);
        for (int i = 1; i < 5000; i++) Next(reader);
        Assert.Equal("1", Next(reader));
        Assert.Equal("9", Next(reader));
        reader.ReadEnd();
    }

    private static string? Next(LcObjectReader reader) => reader.ReadPointer([14, 55], _ => new string((char)('0' + reader.ReadInt32()), 1));

    // The generated record hash is a fixed linear combination of the field hashes, so a file can give every appearance values
    // with one hash. The key must still spread them across buckets.
    [Fact]
    public void FragmentLook_AppearancesThatCollideWithoutSeeding_SpreadAcrossHashBuckets()
    {
        const int multiplier = -1521134295;
        int shift = unchecked(multiplier * multiplier * multiplier);
        var looks = new List<FragmentLook>();
        for (int k = 1; looks.Count < 512; k++)
        {
            float red = BitConverter.Int32BitsToSingle(0x3F800000 + k);
            // The transparency bit pattern that cancels the red change in the unseeded linear hash.
            float transparency = BitConverter.Int32BitsToSingle(unchecked(0x3F000000 - k * shift));
            if (float.IsFinite(transparency))
            {
                looks.Add(new FragmentLook(red, 0, 0, transparency));
            }
        }

        Assert.Equal(looks.Count, looks.Distinct().Count());
        Assert.True(looks.Select(look => look.GetHashCode()).Distinct().Count() > looks.Count * 3 / 4);
    }

    [Fact]
    public void Read_F1_DecodesPosesBoundsAndRecords()
    {
        var f = Read(FormatVectors.F1);
        var box = new BoundingBox3d(new(0, 0, 0), new(1, 1, 0));
        Assert.Equal(2, f.Length);
        Assert.Equal(new Fragment(2, 1, 2, new(10, 0, 0), Quaterniond.Identity, 1.0, box, new FragmentLook(0, 0, 0, 0)), f[0]);
        Assert.Equal(new Fragment(7, 1, 2, Vector3d.Zero, Quaterniond.Identity, -1.0, box, new FragmentLook(0, 0, 0, 0)), f[1]);
    }

    // F1 byte edits (offsets from the F1 layout in FormatVectors), applied with FormatVectors.Patched
    [Theory]
    [InlineData(252, new[] { 0 }, "null pointer in a slot that needs an object")]              // null fragment pointer
    [InlineData(252, new[] { 1, 100 }, "back-reference in a slot that needs a new object")]    // fragment pointer as back-reference
    [InlineData(288, new[] { 1, 104 }, "back-reference to class 93, which this slot does not allow")]
    [InlineData(292, new[] { 93 }, "class 93, which this slot does not allow")]                // pose pointer to a new class-93 object
    [InlineData(12, new[] { 1 }, "f64 alignment pad is not zero")]                             // non-zero f64 pad
    public void Read_InvalidFragments_Throws(int offset, int[] ints, string rule)
        => AssertRule(rule, FormatVectors.Patched(FormatVectors.F1, offset, ints.SelectMany(BitConverter.GetBytes).ToArray()));

    [Theory]
    [InlineData(352, 0.0, "pose scale is 0")]
    [InlineData(352, double.NaN, "pose value is not finite")]
    [InlineData(48, double.PositiveInfinity, "pose value is not finite")]   // class-15 translation x
    [InlineData(96, double.NaN, "pose value is not finite")]                // class-15 rotation w
    public void Read_InvalidPoseValue_Throws(int offset, double value, string rule)
    {
        var bytes = FormatVectors.Patched(FormatVectors.F1, offset, BitConverter.GetBytes(value));
        var ex = Assert.Throws<InvalidDataException>(() => Read(bytes));
        Assert.StartsWith("LcOpNwdFragments at byte ", ex.Message);
        Assert.EndsWith(rule, ex.Message);
    }

    [Theory]   // class-14 translation x, y, z
    [InlineData(double.NaN, 2, 3)]
    [InlineData(1, double.PositiveInfinity, 3)]
    [InlineData(1, 2, double.NaN)]
    public void Read_NonFiniteTranslationOnlyPose_Throws(double x, double y, double z)
        => AssertRule("pose value is not finite", SyntheticFragments.Build(new Frag(2, new(x, y, z), 1, 2, 4, Rec: 1, TranslationOnly: true)));

    [Theory]
    [InlineData(48, float.NaN, "pose value is not finite")]
    [InlineData(60, 1, "class-17 matrix row padding is not zero")]
    [InlineData(96, 0, "class-17 homogeneous coordinate is not 1")]
    [InlineData(100, 1, "f64 alignment pad is not zero")]
    public void Read_InvalidMatrixPose_Throws(int offset, float value, string rule)
    {
        var bytes = SyntheticFragments.Build(new Frag(2, Vector3d.Zero, 1, 2, 4, Rec: 1, LinearPose: [2, 0, 0, 0, 3, 0, 0, 0, 4]));
        AssertRule(rule, FormatVectors.Patched(bytes, offset, BitConverter.GetBytes(value)));
    }

    // Fragment 0 ends at byte 220 and fragment 1 (with its f64 pad) at 304; each later one is 80 bytes: [id][13], D, four ints,
    // a new class-14 pose and two back-references. 150 fragments leave 12,140 bytes after the count: enough for 150 x 80, not 150 x 81.
    [Fact]
    public void Read_StreamOf80ByteFragments_PassesTheCountBound()
    {
        var frags = Enumerable.Range(0, 150)
            .Select(k => new Frag(k, new(k, 0, 0), 1, 2, 4, Rec: 1, SharesGeometryOf: k == 0 ? -1 : 0, TranslationOnly: true))
            .ToArray();
        var bytes = SyntheticFragments.Build(frags);
        Assert.Equal(304 + (148 * 80), bytes.Length);

        var f = Read(bytes);

        Assert.Equal(Enumerable.Range(0, 150).Select(k => new Vector3d(k, 0, 0)), f.Select(x => x.Translation));
    }

    [Theory]
    [InlineData(188, float.PositiveInfinity)]   // class-93 box min x
    [InlineData(208, float.NaN)]                // class-93 box max z
    public void Read_NonFiniteGeometryBox_Throws(int offset, float value)
    {
        var bytes = FormatVectors.Patched(FormatVectors.F1, offset, BitConverter.GetBytes(value));
        var ex = Assert.Throws<InvalidDataException>(() => Read(bytes));
        Assert.StartsWith("LcOpNwdFragments at byte ", ex.Message);
        Assert.EndsWith("geometry box value is not finite", ex.Message);
    }

    [Fact]
    public void Read_ZeroBytesAfterTheEnd_Throws()
        => AssertRule("data does not end at the zero pad to a multiple of 8", FormatVectors.Patched(FormatVectors.F1, -1, new byte[8]));

    [Fact]
    public void LcGraphWriter_RebuildsF1ByteForByte() => Assert.Equal(FormatVectors.F1, BuildF1());

    // each variant would parse under a reader that allows it, so only the observed-slot rule rejects it
    [Theory]
    [InlineData("appearanceNull", "null pointer in a slot that needs an object")]   // fragment 1's appearance = Null()
    [InlineData("materialNull", "null pointer in a slot that needs an object")]     // class 55 with a null material and no class-54 object
    public void Read_ObservedSlotRuleBroken_Throws(string defect, string rule) => AssertRule(rule, BuildF1(defect));

    [Fact]
    public void Read_SharedPose_ReusesTranslationRotationAndScale()
    {
        var fragments = Read(BuildF1("sharedPose"));
        Assert.Equal((fragments[0].Translation, fragments[0].Rotation, fragments[0].Scale),
            (fragments[1].Translation, fragments[1].Rotation, fragments[1].Scale));
    }

    // A null pose (seen in .nwd files saved by Navisworks 2026) places the record at its class-93 centre c, here (0.5, 0.5, 0)
    [Fact]
    public void Read_NullPose_PlacesTheRecordAtItsCentre()
    {
        var f = Read(BuildF1("poseNull"));
        var box = new BoundingBox3d(new(0, 0, 0), new(1, 1, 0));
        Assert.Equal(new Fragment(7, 1, 2, new(0.5, 0.5, 0), Quaterniond.Identity, 1.0, box, new FragmentLook(0, 0, 0, 0)), f[1]);
    }

    // flags & 32 adds an asset slot after the material; the fragments retain their geometry and basic appearance.
    [Theory]
    [InlineData("extra185")]
    [InlineData("extra182")]
    [InlineData("extraNull")]
    public void Read_AppearanceWithExtraSlot_ReadsLikeF1(string variant) =>
        Assert.Equal(Read(FormatVectors.F1), Read(BuildF1(variant)));

    // Bit 64 adds one override word after the asset slot, whatever its value; without bit 64 the same word is rejected.
    [Theory]
    [InlineData(0x61, true, 0)]
    [InlineData(0x61, false, 0)]
    [InlineData(0x61, false, 1)]
    [InlineData(0x61, true, 2)]
    [InlineData(0x71, true, 0)]
    [InlineData(0x71, false, 7)]
    public void Read_AppearanceWithMaterialAsset_ConsumesTrailingWord(int flags, bool useSharedAsset, int trailer)
    {
        var shared = new LcGraphWriter().Int(3).Null().Null();
        shared.New(185);
        shared.Str(null).Str(null).Int(0);
        var table = new SharedNodeTable(shared.ToArray(), readTextures: false);

        string variant = useSharedAsset ? "sharedAsset" : "extra185";
        Assert.Equal(Read(FormatVectors.F1), Read(BuildF1(variant, flags, trailer), table));
        Assert.Throws<InvalidDataException>(() => Read(BuildF1(variant, 0x21, overrides: [2]), table));
    }

    // A slot word of 1 is shared index 1 unless the next word is a finished asset's id. A new geometry, a geometry
    // back-reference or an override word follows it here.
    [Theory]
    [InlineData(0x21, false)]
    [InlineData(0x21, true)]
    [InlineData(0x61, false)]
    [InlineData(0x61, true)]
    public void Read_SharedAssetIndexOne_ReadsLikeF1(int flags, bool geometryBackReference)
    {
        int[] overrides = (flags & 64) != 0 ? [7] : [];

        Assert.Equal(Read(FormatVectors.F1), Read(
            BuildF1("sharedAssetOne", flags, newSecondAppearance: geometryBackReference, overrides: overrides), SharedAssets(2)));
    }

    // Without an entry 1 the same word can only start a back-reference, so the strict pointer rule still applies.
    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(1)]
    public void Read_SharedAssetIndexOneOutsideTheTable_Throws(int? entries)
    {
        var ex = Assert.Throws<InvalidDataException>(() => Read(
            BuildF1("sharedAssetOne", 0x21, overrides: []), entries is int count ? SharedAssets(count) : null));
        Assert.EndsWith("back-reference to unknown id 104", ex.Message);
    }

    // [1][id] of a finished asset stays a back-reference when the table also has an entry 1.
    [Theory]
    [InlineData("extra185")]
    [InlineData("extra182")]
    public void Read_AssetBackReference_TakesPrecedenceOverSharedIndexOne(string variant)
        => Assert.Equal(Read(FormatVectors.F1), Read(BuildF1(variant, assetBackReference: true), SharedAssets(2)));

    [Fact]
    public void Read_SharedAssetIndexOne_TakesTheTextureOfEntryOne()
    {
        var shared = new LcGraphWriter().Int(3);
        foreach (string path in (string[])["zero.png", "one.png", "two.png"])
        {
            shared.New(185);
            shared.Str(MaterialJson(path)).Str(null).Int(0);
        }

        var fragments = Read(BuildF1("sharedAssetOne", 0x21, overrides: []),
            new SharedNodeTable(shared.ToArray(), readTextures: true), readTextures: true);

        Assert.All(fragments, f => Assert.Equal("one.png", f.Look.DiffuseTexturePath));
    }

    private static string MaterialJson(string path) => """
        {"userassets":["surface"],"materials":{
          "surface":{"definition":"Generic","properties":{"colors":{"generic_diffuse":{
            "IsConnectionEnabled":true,"connections":["bitmap"]}}}},
          "bitmap":{"definition":"UnifiedBitmap","properties":{"uris":{"unifiedbitmap_Bitmap":{"values":["PATH"]}}}}}}
        """.Replace("PATH", path, StringComparison.Ordinal);

    private static SharedNodeTable SharedAssets(int count)
    {
        var shared = new LcGraphWriter().Int(count);
        for (int i = 0; i < count; i++)
        {
            shared.New(185);
            shared.Str(null).Str(null).Int(0);
        }

        return new SharedNodeTable(shared.ToArray(), readTextures: false);
    }

    // One override word for each of the bits 64, 2 and 4, and one more for bit 8 from format version 405 (for bit 2 before).
    [Theory]
    [InlineData(0x21, null, 0)]
    [InlineData(0x61, null, 1)]
    [InlineData(0x71, null, 1)]
    [InlineData(0x41, null, 1)]
    [InlineData(0x29, 448, 1)]
    [InlineData(0x29, 405, 1)]
    [InlineData(0x29, 404, 0)]
    [InlineData(0x23, 448, 1)]
    [InlineData(0x23, 404, 2)]
    [InlineData(0x25, 448, 1)]
    [InlineData(0x27, 448, 2)]
    [InlineData(0x2F, 448, 3)]
    [InlineData(0x2F, 404, 3)]
    [InlineData(0x6F, 448, 4)]
    [InlineData(0x6F, null, 4)]
    [InlineData(0x0B, 404, 2)]
    public void Read_AppearanceOverrideWords_FollowTheFlags(int flags, int? version, int words)
    {
        string? variant = (flags & 32) != 0 ? "extra185" : null;
        int[] overrides = [.. Enumerable.Range(0, words).Select(i => (i * 0x01010101) + 7)];

        Assert.Equal(Read(FormatVectors.F1),
            Read(BuildF1(variant, flags, overrides: overrides), formatVersion: version));
        Assert.Throws<InvalidDataException>(() =>
            Read(BuildF1(variant, flags, overrides: [.. overrides, 7]), formatVersion: version));
    }

    // Without bit 1 the appearance writes no class-54 object; the look keeps its asset slot and is marked as having no material.
    [Theory]
    [InlineData(0x00)]
    [InlineData(0x20)]
    [InlineData(0x40)]
    public void Read_AppearanceWithoutMaterialBit_HasNoMaterial(int flags)
    {
        string? variant = (flags & 32) != 0 ? "extra185" : null;
        int[] overrides = (flags & 64) != 0 ? [3] : [];
        var noMaterial = new FragmentLook(0, 0, 0, 0, NoMaterial: true);

        Assert.Equal(Read(FormatVectors.F1).Select(f => f with { Look = noMaterial }),
            Read(BuildF1(variant, flags, overrides: overrides)));
    }

    // When both rules fail, the error is the one from the rule that read further into the stream.
    [Fact]
    public void Read_FlagRuleReachesFurther_ReportsItsError()
        => AssertRule("geometry box value is not finite", BuildF1("extra185nanBox", 0x23, overrides: [7]));

    [Fact]
    public void Read_EarlierRuleReachesFurther_ReportsItsError()
        => AssertRule("geometry box value is not finite", BuildF1("extra185nanBox", appearanceFlags: 0x61, appearanceTrailer: null));

    [Fact]
    public void Read_Appearance61WithoutTrailingWord_PreservesFragments()
    {
        Assert.Equal(Read(FormatVectors.F1),
            Read(BuildF1("extra185", appearanceFlags: 0x61, appearanceTrailer: null)));
    }

    [Fact]
    public void Read_Appearance61BeforeGeometryBackReference_PreservesFragments()
    {
        Assert.Equal(Read(FormatVectors.F1),
            Read(BuildF1("extra185", appearanceFlags: 0x61, appearanceTrailer: null, newSecondAppearance: true)));
    }

    [Fact]
    public void Read_InlineAssetWithZeroBeforeNewGeometry_PreservesFragments()
    {
        Assert.Equal(Read(FormatVectors.F1),
            Read(BuildF1("extra185", appearanceFlags: 0x21, inlineGeometryMarker: true)));
    }

    [Fact]
    public void Read_InlineLegacyAssetTakesPrecedenceOverSameSharedIndex()
    {
        var shared = new LcGraphWriter().Int(110);
        for (int i = 0; i < 110; i++) shared.Null();
        var table = new SharedNodeTable(shared.ToArray(), readTextures: false);

        Assert.Equal(Read(FormatVectors.F1), Read(BuildF1("extra182"), table));
    }

    [Fact]
    public void Read_UnknownLegacyAssetField_RejectsRatherThanMovingTheGeometryPointer()
        => AssertRule("unsupported class-182 property type 99", BuildF1("bad182Type"));

    private static void LegacyAsset(LcGraphWriter w, bool malformed)
    {
        w.New(182);
        w.Str("Library").Str("Material").Int(3);
        w.Int(malformed ? 99 : 11).Int(0).Str("connection").Int(1).Int(1).Int(1);
        w.New(182);
        w.Str("Library").Str("Texture").Int(0);
        int schema = w.New(183);
        w.Str("Schema").Str("Texture").Str("<AssetSchema/>").Null();
        LegacyMetadata(w);
        w.Int(16).Int(0).Str("optional-id").Int(1).Int(1).Int(0).Int(0);
        w.Int(15).Int(0).Str("finish").Int(2).Int(1).Int(0);
        w.Int(1).Int(0).Str("glossy").Int(1).Str("matte");
        w.Ref(schema);
        LegacyMetadata(w);
    }

    private static void LegacyMetadata(LcGraphWriter w)
    {
        w.Int(0).Int(0).Int(0).Int(0); // GUID
        w.Int(1).Str("thumbnail.png").Int(0).Int(1).Str("material");
        w.Str("Identifier").Str("Swatch").Str("Description");
    }

    private static void AssertRule(string rule, byte[] bytes)
    {
        var ex = Assert.Throws<InvalidDataException>(() => Read(bytes));
        Assert.StartsWith("LcOpNwdFragments at byte ", ex.Message);
        Assert.EndsWith(": " + rule, ex.Message);
    }

    // The F1 layout documented in FormatVectors; a variant changes the shared class 55 or fragment 1 as its row says.
    private static byte[] BuildF1(string? variant = null, int? appearanceFlags = null, int? appearanceTrailer = 0,
        bool inlineGeometryMarker = false, bool newSecondAppearance = false, int[]? overrides = null,
        bool assetBackReference = false)
    {
        bool nanBox = variant?.EndsWith("nanBox", StringComparison.Ordinal) == true;
        if (nanBox)
        {
            variant = variant![..^"nanBox".Length];
            variant = variant.Length == 0 ? null : variant;
        }

        var w = new LcGraphWriter();
        w.Int(2);
        w.New(13);
        w.Double(1.0).Int(2).Int(4).Int(0).Int(2);
        int pose = w.New(15);
        w.Double(10).Double(0).Double(0);
        w.Double(0).Double(0).Double(0).Double(1);
        int appearance = w.New(55);
        int asset = w.Next + 1; // after the class-54 object
        if (newSecondAppearance)
        {
            Appearance(w, null, null, null);
        }
        else
        {
            Appearance(w, variant, appearanceFlags, appearanceTrailer, overrides);
        }
        if (inlineGeometryMarker)
        {
            w.Int(0);
        }

        int geometry = w.New(93);
        w.Float(nanBox ? float.NaN : 0).Float(0).Float(0).Float(1).Float(1).Float(0);
        w.Double(0.5).Double(0.5).Double(0);
        w.Float(0).Int(7).Int(1);

        w.New(13);
        w.Double(1.0).Int(2).Int(4).Int(0).Int(7);
        if (variant == "sharedPose")
        {
            w.Ref(pose);
        }
        else if (variant == "poseNull")
        {
            w.Null();
        }
        else
        {
            w.New(16);
            w.Double(0).Double(0).Double(0);
            w.Double(0).Double(0).Double(0).Double(1);
            w.Double(-1);
        }

        if (variant == "appearanceNull")
        {
            w.Null();
        }
        else if (assetBackReference)
        {
            w.New(55);
            w.Int(33);
            w.New(54);
            for (int i = 0; i < 14; i++)
            {
                w.Int(0);
            }

            w.Ref(asset);
        }
        else if (newSecondAppearance)
        {
            w.New(55);
            Appearance(w, variant, appearanceFlags, appearanceTrailer, overrides);
        }
        else
        {
            w.Ref(appearance);
        }

        w.Ref(geometry);
        return w.ToArray();
    }

    // Class-55 body: [flags][ptr 54], then [ptr 185 or null] when flags & 32. Non-null overrides replace the trailing word, and the
    // class-54 object is then written only for flags & 1.
    private static void Appearance(LcGraphWriter w, string? variant, int? appearanceFlags, int? appearanceTrailer, int[]? overrides = null)
    {
        int flags = appearanceFlags ?? (variant is "extra182" or "bad182Type" or "extra185" or "extraNull" ? 33 : 1);
        w.Int(flags);
        if (variant == "materialNull")
        {
            w.Null();
            return;
        }

        if (overrides is null || (flags & 1) != 0)
        {
            w.New(54);
            for (int i = 0; i < 14; i++)
            {
                w.Int(0);
            }
        }

        if (variant == "sharedAsset")
        {
            w.Int(2);
        }
        else if (variant == "sharedAssetOne")
        {
            w.Int(1);
        }
        else if (variant == "extra185")
        {
            w.New(185);
            w.Str("j").Str("i").Int(0);
        }
        else if (variant is "extra182" or "bad182Type")
        {
            LegacyAsset(w, malformed: variant == "bad182Type");
        }
        else if (variant == "extraNull")
        {
            w.Null();
        }

        if (overrides is not null)
        {
            foreach (int word in overrides)
            {
                w.Int(word);
            }
        }
        else if (appearanceFlags is 0x61 or 0x71 && appearanceTrailer is int trailer)
        {
            w.Int(trailer);
        }
    }
}
