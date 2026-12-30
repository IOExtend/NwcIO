using System.Buffers.Binary;
using System.Runtime.ExceptionServices;
using NwcIO.Model;

namespace NwcIO.Internal.Parsing;

/// <summary>
/// One class-13 fragment (docs/format-notes.md §2.4): <paramref name="Seq"/> is its leaf's expanded preorder index, <paramref name="Record"/>
/// the 1-based geometry record (class-93 <c>rec</c>), <paramref name="PrimitiveCount"/> the fragment int <c>a</c>, <paramref name="Look"/>
/// the colour of its appearance. The pose uses <paramref name="Matrix"/> when present, otherwise <c>Scale * R(Rotation) * v + Translation</c>.
/// </summary>
internal readonly record struct Fragment(
    int Seq,
    int Record,
    int PrimitiveCount,
    Vector3d Translation,
    Quaterniond Rotation,
    double Scale,
    BoundingBox3d Bounds,
    FragmentLook Look,
    double[]? Matrix = null);

/// <summary>
/// The class-54 diffuse colour (floats 3, 4, 5) and transparency (float 13) of a fragment's appearance (docs/format-notes.md §2.4).
/// <paramref name="NoMaterial"/> marks an appearance whose flags omit the class-54 material; its colour fields are then zero.
/// </summary>
internal readonly record struct FragmentLook(float R, float G, float B, float Transparency, string? DiffuseTexturePath = null,
    bool NoMaterial = false)
{
    // HashCode.Combine seeds the mixing, so crafted colour and transparency values cannot share one hash bucket.
    public override int GetHashCode() => HashCode.Combine(R, G, B, Transparency, DiffuseTexturePath, NoMaterial);
}

/// <summary>Strict reader of the <c>LcOpNwdFragments</c> object graph (docs/format-notes.md §2.2, §2.4).</summary>
internal static class FragmentParser
{
    private const string Segment = "LcOpNwdFragments";

    // Slot families as observed (docs/format-notes.md §2.4).
    private static ReadOnlySpan<int> FragmentClasses => [13];

    private static ReadOnlySpan<int> PoseClasses => [14, 15, 16, 17];

    private static ReadOnlySpan<int> AppearanceClasses => [55];

    private static ReadOnlySpan<int> MaterialClasses => [54];

    private static ReadOnlySpan<int> ExtraClasses => [182, 185];

    private static ReadOnlySpan<int> GeometryClasses => [93];

    // Bodies without pointers, and class 13, which no slot can reference and which is therefore never read again.
    private static readonly int[] RereadableClasses = [13, 14, 15, 16, 17, 54, 93];

    /// <param name="formatVersion">The container's format version, which selects the class-55 override bits; null for current files.</param>
    public static Fragment[] Read(byte[] data, SharedNodeTable? sharedNodes = null, bool readTextures = false, bool compact = false,
        int? formatVersion = null)
        => ReadWithFallback(data, null, sharedNodes, readTextures, formatVersion, (parser, _) => parser.ReadStream(HasPaddedCount(data), compact));

    /// <summary>Checks the whole stream without keeping its fragments. Returns whether <see cref="Replay"/> needs the legacy trailer rules.</summary>
    public static bool Check(byte[] data, SharedNodeTable? sharedNodes, bool readTextures, int? formatVersion)
        => ReadWithFallback(data, RereadableClasses, sharedNodes, readTextures, formatVersion, (parser, legacyTrailers) =>
        {
            int count = parser.ReadCount(HasPaddedCount(data));
            for (int i = 0; i < count; i++) parser.ReadNext(out _);
            parser.ReadEnd();
            return legacyTrailers;
        });

    /// <summary>Reads the fragments of a stream that passed <see cref="Check"/> one at a time. Each enumeration reads it again.</summary>
    public static IEnumerable<Fragment> Replay(byte[] data, SharedNodeTable? sharedNodes, bool readTextures, int? formatVersion, bool legacyTrailers)
    {
        var reader = new LcObjectReader(data, Segment, rereadableClasses: RereadableClasses);
        var parser = new Parser(reader, sharedNodes, readTextures, formatVersion ?? int.MaxValue, legacyTrailers);
        int count = parser.ReadCount(HasPaddedCount(data));
        for (int i = 0; i < count; i++)
        {
            parser.ReadNext(out var fragment);
            yield return fragment;
        }

        parser.ReadEnd();
    }

    private static bool HasPaddedCount(byte[] data) => data.Length >= 16 && BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(4)) == 0 &&
        BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(8)) == 100 && BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(12)) == 13;

    private static T ReadWithFallback<T>(byte[] data, int[]? rereadableClasses, SharedNodeTable? sharedNodes, bool readTextures, int? formatVersion,
        Func<Parser, bool, T> read)
    {
        var reader = new LcObjectReader(data, Segment, rereadableClasses: rereadableClasses);
        try
        {
            return read(new Parser(reader, sharedNodes, readTextures, formatVersion ?? int.MaxValue, legacyTrailers: false), false);
        }
        catch (InvalidDataException flagRuleError)
        {
            // Streams the earlier trailer rules read keep reading. Report the attempt that reached further (docs/format-notes.md §2.4).
            var legacy = new LcObjectReader(data, Segment, rereadableClasses: rereadableClasses);
            try
            {
                return read(new Parser(legacy, sharedNodes, readTextures, formatVersion ?? int.MaxValue, legacyTrailers: true), true);
            }
            catch (InvalidDataException) when (legacy.Position <= reader.Position)
            {
                ExceptionDispatchInfo.Throw(flagRuleError);
                throw;
            }
        }
    }

    private readonly record struct Pose(Vector3d Translation, Quaterniond Rotation, double Scale, double[]? Matrix = null);

    private readonly record struct GeometryReference(BoundingBox3d Bounds, int Record, Vector3d Centre);

    private sealed class Parser
    {
        // The shortest fragment has a null pose and back-references for appearance and geometry.
        private const int MinFragmentBytes = 8 + 8 + 16 + 4 + 8 + 8;

        private readonly LcObjectReader _reader;
        private readonly Func<int, object> _readBody;
        private readonly Func<int, Fragment> _readFragment;
        private readonly Func<int, Pose> _readPose;
        private readonly Func<int, GeometryReference> _readGeometry;
        private readonly SharedNodeTable? _sharedNodes;
        private readonly bool _readTextures;
        private readonly int _formatVersion;
        private readonly bool _legacyTrailers;

        public Parser(LcObjectReader reader, SharedNodeTable? sharedNodes, bool readTextures, int formatVersion, bool legacyTrailers)
        {
            _reader = reader;
            _readBody = ReadBody;
            _readFragment = ReadFragment;
            _readPose = ReadPoseBody;
            _readGeometry = ReadGeometry;
            _sharedNodes = sharedNodes;
            _readTextures = readTextures;
            _formatVersion = formatVersion;
            _legacyTrailers = legacyTrailers;
        }

        // [n] PTR{n}, each a new class 13, then padding to the stream's alignment (docs/format-notes.md §2.4).
        public Fragment[] ReadStream(bool paddedCount, bool compact)
        {
            var fragments = new Fragment[ReadCount(paddedCount)];
            for (int i = 0; i < fragments.Length; i++)
            {
                ReadNext(out fragments[i]);
            }

            _reader.ReadEnd(compact ? 4 : 8);
            return fragments;
        }

        public int ReadCount(bool paddedCount)
        {
            int count = _reader.ReadCount(MinFragmentBytes);
            if (paddedCount) _reader.ReadInt32();
            return count;
        }

        public void ReadNext(out Fragment fragment) =>
            _reader.TryReadPointer(FragmentClasses, _readFragment, out fragment, allowNull: false, allowBackReference: false);

        public void ReadEnd() => _reader.ReadEnd();

        private Pose ReadPoseBody(int classId) => classId switch
        {
            14 => new Pose(ReadTranslation(), Quaterniond.Identity, 1.0),
            15 => ReadPose(scaled: false),
            16 => ReadPose(scaled: true),
            17 => ReadMatrixPose(),
            _ => throw new InvalidOperationException($"class {classId} is not a pose"),
        };

        private object ReadBody(int classId) => classId switch
        {
            55 => ReadAppearance(),
            54 => ReadMaterial(),
            182 => LegacyAppearanceAssetParser.ReadAsset(_reader, _readBody),
            183 => LegacyAppearanceAssetParser.ReadSchema(_reader, _readBody),
            185 => HierarchyParser.ReadMaterialJson(_reader, _readTextures),
            _ => throw new InvalidOperationException($"class {classId} has no body reader"),
        };

        // Class 13: [f64 D][a][b][c][seq][ptr pose][ptr appearance][ptr geometry]; D, b and c are dropped.
        private Fragment ReadFragment(int _)
        {
            _reader.ReadDouble();
            int primitiveCount = _reader.ReadInt32();
            _reader.ReadInt32();
            _reader.ReadInt32();
            int seq = _reader.ReadInt32();

            bool hasPose = _reader.TryReadPointer(PoseClasses, _readPose, out var pose);
            var look = (FragmentLook)_reader.ReadPointer(AppearanceClasses, _readBody, allowNull: false)!;
            _reader.TryReadPointer(GeometryClasses, _readGeometry, out var geometry, allowNull: false);
            if (!hasPose) pose = new Pose(geometry.Centre, Quaterniond.Identity, 1.0);
            return new Fragment(seq, geometry.Record, primitiveCount, pose.Translation, pose.Rotation, pose.Scale,
                geometry.Bounds, look, pose.Matrix);
        }

        // Class 14: [3 f64 t], a translation.
        private Vector3d ReadTranslation() => new(ReadFinite(), ReadFinite(), ReadFinite());

        // Class 15: [3 f64 t][4 f64 q xyzw]; class 16 adds [f64 s].
        private Pose ReadPose(bool scaled)
        {
            var translation = ReadTranslation();
            var rotation = new Quaterniond(ReadFinite(), ReadFinite(), ReadFinite(), ReadFinite());
            double scale = scaled ? ReadFinite() : 1.0;
            if (scale == 0)
            {
                throw _reader.Fail("pose scale is 0");
            }

            return new Pose(translation, rotation, scale);
        }

        // Class 17: three padded f32 basis rows, f32 homogeneous coordinate, aligned f64 translation.
        private Pose ReadMatrixPose()
        {
            var x = ReadMatrixRow();
            var y = ReadMatrixRow();
            var z = ReadMatrixRow();
            if (_reader.ReadSingle() != 1)
            {
                throw _reader.Fail("class-17 homogeneous coordinate is not 1");
            }

            var translation = ReadTranslation();
            double orientation = Vector3d.Dot(x, Vector3d.Cross(y, z)) < 0 ? -1.0 : 1.0;
            return new Pose(translation, Quaterniond.Identity, orientation,
            [
                x.X, x.Y, x.Z, 0.0,
                y.X, y.Y, y.Z, 0.0,
                z.X, z.Y, z.Z, 0.0,
                translation.X, translation.Y, translation.Z, 1.0,
            ]);
        }

        private Vector3d ReadMatrixRow()
        {
            var row = new Vector3d(_reader.ReadSingle(), _reader.ReadSingle(), _reader.ReadSingle());
            if (!double.IsFinite(row.X) || !double.IsFinite(row.Y) || !double.IsFinite(row.Z))
            {
                throw _reader.Fail("pose value is not finite");
            }

            if (_reader.ReadSingle() != 0)
            {
                throw _reader.Fail("class-17 matrix row padding is not zero");
            }

            return row;
        }

        private double ReadFinite()
        {
            double value = _reader.ReadDouble();
            return double.IsFinite(value) ? value : throw _reader.Fail("pose value is not finite");
        }

        // Class 55: [flags], [ptr 54] when flags & 1, [ptr 182/185, a shared index, or null] when flags & 32, then one override word
        // for each of the bits 64, 2 and 4, and one more for bit 8 from format version 405 (for bit 2 before).
        private FragmentLook ReadAppearance()
        {
            int flags = _reader.ReadInt32();
            if (_legacyTrailers)
            {
                return ReadLegacyAppearance(flags);
            }

            var look = (flags & 1) != 0
                ? (FragmentLook)_reader.ReadPointer(MaterialClasses, _readBody, allowNull: false)!
                : new FragmentLook(0, 0, 0, 0, NoMaterial: true);
            if ((flags & 32) != 0)
            {
                look = look with { DiffuseTexturePath = ReadAppearanceAsset(out _) };
            }

            // The override values are consumed; their meaning is not documented.
            foreach (int bit in (ReadOnlySpan<int>)[64, 2, 4])
            {
                if ((flags & bit) != 0)
                {
                    _reader.ReadInt32();
                }
            }

            if ((flags & (_formatVersion >= 405 ? 8 : 2)) != 0)
            {
                _reader.ReadInt32();
            }

            return look;
        }

        // The rules used before the flag rule: a class-54 material always, then a trailing word only for the observed cases.
        private FragmentLook ReadLegacyAppearance(int flags)
        {
            var look = (FragmentLook)_reader.ReadPointer(MaterialClasses, _readBody, allowNull: false)!;
            if ((flags & 32) == 0) return look;

            string? texturePath = ReadAppearanceAsset(out bool newInlineAsset);
            if (flags == 0x71 && _reader.ReadInt32() != 0)
            {
                throw _reader.Fail("appearance flag 0x71 has a nonzero trailing word");
            }

            // For flag 0x61, a 1 before a new geometry is a trailer. A geometry back-reference uses an earlier id.
            if ((flags == 0x61 && (_reader.PeekInt32() == 0 || _reader.NextWordsAre([1, _reader.Next, 93]))) ||
                (newInlineAsset && _reader.NextWordsAre([0, _reader.Next, 93])))
            {
                _reader.ReadInt32();
            }

            return look with { DiffuseTexturePath = texturePath };
        }

        // The material-asset slot: a class-182 or class-185 pointer, null, or a shared index into LcOpSharedNodes.
        private string? ReadAppearanceAsset(out bool newInlineAsset)
        {
            newInlineAsset = false;
            string? texturePath = null;
            if (_reader.NextIsPointer(182) || _sharedNodes?.TryReadMaterial(_reader, out texturePath) != true)
            {
                newInlineAsset = _reader.PeekInt32() == _reader.Next;
                texturePath = _reader.ReadPointer(ExtraClasses, _readBody) as string;
            }

            return texturePath;
        }

        // Class 54: 14 x f32: ambient 0-2, diffuse 3-5, specular 6-8, emissive 9-11, shininess 12, transparency 13.
        private FragmentLook ReadMaterial()
        {
            Span<float> v = stackalloc float[14];
            for (int i = 0; i < v.Length; i++)
            {
                v[i] = _reader.ReadSingle();
                if (!float.IsFinite(v[i]))
                {
                    throw _reader.Fail("class-54 value is not finite");
                }
            }

            return new FragmentLook(v[3], v[4], v[5], v[13]);
        }

        // Class 93: [6 f32 bbox: min xyz, max xyz][3 f64 c][f32 f][key][rec]; f and key are dropped.
        private GeometryReference ReadGeometry(int _)
        {
            var min = new Vector3d(ReadBoxValue(), ReadBoxValue(), ReadBoxValue());
            var max = new Vector3d(ReadBoxValue(), ReadBoxValue(), ReadBoxValue());
            // c: the record's centre, as the pose translation of a posed fragment in its partition's frame.
            var centre = new Vector3d(ReadFinite(), ReadFinite(), ReadFinite());
            _reader.ReadSingle();
            _reader.ReadInt32();
            return new GeometryReference(new BoundingBox3d(min, max), _reader.ReadInt32(), centre);
        }

        private float ReadBoxValue()
        {
            float value = _reader.ReadSingle();
            return float.IsFinite(value) ? value : throw _reader.Fail("geometry box value is not finite");
        }
    }
}
