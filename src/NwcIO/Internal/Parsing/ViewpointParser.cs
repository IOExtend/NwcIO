using System.Buffers.Binary;
using System.Text;
using System.Text.Unicode;
using NwcIO.Internal.Container;
using NwcIO.Model;
using NwcIO.Model.Sectioning;

namespace NwcIO.Internal.Parsing;

/// <summary>
/// Parses saved viewpoints and camera orientation records from Navisworks container streams.
/// </summary>
internal static class ViewpointParser
{
    internal const int MinNameBytes = 2;
    internal const int MaxNameBytes = 120;

    private static readonly Encoding Encoding866;
    private static readonly Encoding Encoding1251;

    static ViewpointParser()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        Encoding866 = Encoding.GetEncoding(866);
        Encoding1251 = Encoding.GetEncoding(1251);
    }

    /// <summary>
    /// Parses all saved viewpoints from the provided viewpoint stream.
    /// </summary>
    public static IReadOnlyList<NwcSavedViewpoint> Parse(LcRawStream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return Parse(stream.Data);
    }

    /// <summary>
    /// Parses all saved viewpoints from raw stream bytes.
    /// </summary>
    public static IReadOnlyList<NwcSavedViewpoint> Parse(byte[] data)
    {
        if (data is null || data.Length < 120)
        {
            return Array.Empty<NwcSavedViewpoint>();
        }

        var results = new List<NwcSavedViewpoint>();
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);

        int pos = 0;
        int maxOffset = data.Length - 100;

        while (pos <= maxOffset)
        {
            int tag = ReadInt32(data, pos);
            int projection = ReadInt32(data, pos + 4);

            // Tag 517 (0x0205) is the primary Navisworks camera viewpoint record marker.
            // The int after it is the projection: 0 perspective, 1 orthographic.
            if (tag == 517 && projection is 0 or 1)
            {
                double qx = BinaryPrimitives.ReadDoubleLittleEndian(data.AsSpan(pos + 36));
                double qy = BinaryPrimitives.ReadDoubleLittleEndian(data.AsSpan(pos + 44));
                double qz = BinaryPrimitives.ReadDoubleLittleEndian(data.AsSpan(pos + 52));
                double qw = BinaryPrimitives.ReadDoubleLittleEndian(data.AsSpan(pos + 60));

                double x = BinaryPrimitives.ReadDoubleLittleEndian(data.AsSpan(pos + 12));
                double y = BinaryPrimitives.ReadDoubleLittleEndian(data.AsSpan(pos + 20));
                double z = BinaryPrimitives.ReadDoubleLittleEndian(data.AsSpan(pos + 28));

                // Any unit quaternion is a valid rotation, including those with W = 0 (180° turns)
                double normSq = qx * qx + qy * qy + qz * qz + qw * qw;
                if (Math.Abs(normSq - 1.0) < 0.01 && double.IsFinite(x) && double.IsFinite(y) && double.IsFinite(z))
                {

                    double aspect = BinaryPrimitives.ReadDoubleLittleEndian(data.AsSpan(pos + 68));
                    double focal = BinaryPrimitives.ReadDoubleLittleEndian(data.AsSpan(pos + 76));
                    double nearDist = BinaryPrimitives.ReadDoubleLittleEndian(data.AsSpan(pos + 92));

                    string name = ExtractViewName(data, pos, results.Count + 1);
                    int nextPos = pos + 100;
                    var extension = TryReadViewpointExtension(data, nextPos, out int extensionEnd);
                    var comments = extension is not null ? extension.Comments : ExtractNearbyComments(data, pos);
                    if (extension is not null)
                    {
                        nextPos = extensionEnd;
                    }

                    // De-duplicate exact repeats of heuristic records. A writer trailer makes each record
                    // distinct (id, section planes), so those are never dropped.
                    string dedupeKey = FormattableString.Invariant($"{name}:{x:F2}:{y:F2}:{z:F2}:{qx:F3}:{qy:F3}:{qz:F3}:{qw:F3}");
                    if (extension is not null || seenKeys.Add(dedupeKey))
                    {
                        var camera = new NwcCamera
                        {
                            Position = new Vector3d(x, y, z),
                            Rotation = new Quaterniond(qx, qy, qz, qw),
                            FocalDistance = focal > 0 ? focal : 1.0,
                            // Offset +84 holds radians or a view height in real files, so only the trailer carries degrees.
                            FieldOfView = extension?.FieldOfView is > 0 ? extension.FieldOfView : 60.0,
                            AspectRatio = aspect > 0 ? aspect : 1.0,
                            NearDistance = nearDist > 0 ? nearDist : 0.1,
                            FarDistance = extension?.FarDistance is > 0 ? extension.FarDistance : focal > 0 ? focal * 10.0 : 10000.0,
                            Projection = extension?.Projection ?? (projection == 1
                                ? NwcCameraProjection.Orthographic
                                : NwcCameraProjection.Perspective),
                        };

                        results.Add(new NwcSavedViewpoint
                        {
                            Id = extension?.Id,
                            IsCameraApproximated = extension is null,
                            Name = name,
                            Camera = camera,
                            Comments = comments,
                            SectionPlanes = extension?.SectionPlanes ?? Array.Empty<NwcSectionPlane>(),
                            SectionBox = extension?.SectionBox,
                        });
                    }

                    // Advance past this viewpoint block
                    pos = nextPos;
                    continue;
                }
            }

            pos += 4;
        }

        return results;
    }

    // LcOpSavedViewsElement has named folder and view records. Review state after a camera
    // varies by version, so identify views by their complete named header and aligned camera.
    public static IReadOnlyList<NwcSavedViewpoint> ParseSavedViewsElement(
        byte[] data, ICollection<NwcDiagnostic>? diagnostics = null)
    {
        const int nameLimit = 64 * 1024;
        const int viewHeader = 24; // two words around the source GUID
        const int cameraHeader = 8;
        const int cameraBytes = 11 * sizeof(double);
        if (data.Length < sizeof(int) || ReadInt32(data, 0) < 0 || ReadInt32(data, 0) > data.Length / sizeof(int))
        {
            throw new InvalidDataException("Invalid saved-views entry count.");
        }

        if (ReadInt32(data, 0) == 0)
        {
            if (data.Length <= 8 && data.AsSpan(sizeof(int)).IndexOfAnyExcept((byte)0) < 0)
            {
                return [];
            }
            throw new InvalidDataException("An empty saved-views entry has an unexpected payload.");
        }

        var views = new List<NwcSavedViewpoint>();
        var cameraOffsets = new HashSet<int>();
        // Separate views store their overrides in separate bytes, so only overlapping records can read more than the stream holds.
        long remainingReviewBytes = data.Length;
        for (int offset = sizeof(int); offset <= data.Length - viewHeader - cameraHeader - cameraBytes - 8; offset += 4)
        {
            if (ReadInt32(data, offset) != 0) // named view entry
            {
                continue;
            }

            int length = ReadInt32(data, offset + sizeof(int));
            int nameStart = offset + 2 * sizeof(int);
            if (length < 0 || length > nameLimit || length > data.Length - nameStart - viewHeader - cameraHeader - cameraBytes)
            {
                continue;
            }

            int header = (nameStart + length + 3) & ~3;
            int tag = header + viewHeader;
            int aligned = (tag + cameraHeader + 7) & ~7;
            int version = ReadInt32(data, tag);
            if (aligned + cameraBytes > data.Length || version is not (517 or 847 or 887 or 895 or 1919) ||
                ReadInt32(data, tag + sizeof(int)) is not (0 or 1) ||
                ReadInt32(data, header) != 0 || ReadInt32(data, tag - sizeof(int)) != 0 ||
                data.AsSpan(nameStart + length, header - nameStart - length).IndexOfAnyExcept((byte)0) >= 0 ||
                data.AsSpan(tag + cameraHeader, aligned - tag - cameraHeader).IndexOfAnyExcept((byte)0) >= 0)
            {
                continue;
            }

            var nameBytes = data.AsSpan(nameStart, length);
            if (!Utf8.IsValid(nameBytes) || nameBytes.Contains((byte)0))
            {
                continue;
            }

            var name = Encoding.UTF8.GetString(nameBytes);
            double Reading(int i) => BinaryPrimitives.ReadDoubleLittleEndian(data.AsSpan(aligned + i * sizeof(double)));
            var position = new Vector3d(Reading(0), Reading(1), Reading(2));
            var rotation = new Quaterniond(Reading(3), Reading(4), Reading(5), Reading(6));
            double norm = rotation.X * rotation.X + rotation.Y * rotation.Y + rotation.Z * rotation.Z + rotation.W * rotation.W;
            double aspect = Reading(7);
            double lens = Reading(8);
            double near = Reading(9);
            double far = Reading(10);
            bool orthographic = ReadInt32(data, tag + sizeof(int)) == 1;
            if (name.Any(char.IsControl) || !double.IsFinite(position.X) || !double.IsFinite(position.Y) || !double.IsFinite(position.Z) ||
                !(Math.Abs(norm - 1) < 0.01) || !double.IsFinite(aspect) || aspect <= 0 ||
                !double.IsFinite(lens) || lens <= 0 || (!orthographic && lens >= Math.PI) ||
                !double.IsFinite(near) || !double.IsFinite(far) || near < 0 || far <= near)
            {
                continue;
            }

            if (!cameraOffsets.Add(tag))
            {
                throw new InvalidDataException("Ambiguous saved-view camera header.");
            }

            var id = new Guid(data.AsSpan(header + sizeof(int), 16));
            int sectionStart = aligned + cameraBytes + (version switch { 847 => 144, 887 => 152, 895 => 160, 1919 => 168, _ => 0 });
            const int sectionBytes = 736;
            bool hasSectionLayout = sectionStart <= data.Length - sectionBytes && ReadInt32(data, sectionStart + 104) == 6;
            var section = hasSectionLayout ? TryReadNativeSection(data, sectionStart, name, diagnostics) : null;
            var review = hasSectionLayout ? NativeViewReview.Read(data, sectionStart + sectionBytes, ref remainingReviewBytes) : default;
            double focal = version == 1919 && hasSectionLayout
                ? BinaryPrimitives.ReadDoubleLittleEndian(data.AsSpan(sectionStart)) : 0;
            // Use the authored focal distance where it is decoded. Older perspective cameras use the clip interval.
            // For orthographic views the equivalent FOV at one view height gives exactly the stored height.
            views.Add(new NwcSavedViewpoint
            {
                Id = id == Guid.Empty ? null : id,
                Name = name,
                HasSectionState = section.HasValue,
                SectionPlanes = section?.Planes ?? [],
                SectionBox = section?.Box,
                HiddenNodeIds = review.Hidden,
                RequiredNodeIds = review.Required,
                AppearanceOverrides = review.Appearance,
                HasUnsupportedReviewOverrides = review.Unsupported,
                Camera = new NwcCamera
                {
                    Position = position,
                    Rotation = rotation,
                    AspectRatio = aspect,
                    FocalDistance = orthographic ? lens : double.IsFinite(focal) && focal > 0 ? focal : near + (far - near) / 2,
                    FieldOfView = (orthographic ? 2 * Math.Atan(0.5) : lens) * 180 / Math.PI,
                    NearDistance = near,
                    FarDistance = far,
                    Projection = orthographic ? NwcCameraProjection.Orthographic : NwcCameraProjection.Perspective,
                },
            });
        }

        if (views.Count == 0)
        {
            throw new InvalidDataException("No supported saved-view cameras in the named stream.");
        }
        return views;
    }

    private static (IReadOnlyList<NwcSectionPlane> Planes, NwcSectionBox? Box)? TryReadNativeSection(
        byte[] data, int start, string viewName, ICollection<NwcDiagnostic>? diagnostics)
    {
        try
        {
            return ReadNativeSection(data, start);
        }
        catch (InvalidDataException ex)
        {
            diagnostics?.Add(new NwcDiagnostic(
                NwcDiagnosticSeverity.Warning,
                "saved-view-section-unreadable",
                $"Saved view '{viewName}' has an unreadable section: {ex.Message}"));
            return null;
        }
    }

    private static (IReadOnlyList<NwcSectionPlane> Planes, NwcSectionBox? Box) ReadNativeSection(
        byte[] data, int start)
    {
        int mode = ReadInt32(data, start + 648);
        int enabled = ReadInt32(data, start + 652);
        if (mode is not (0 or 1) || enabled is not (0 or 1))
        {
            throw new InvalidDataException("Invalid saved-view section mode or enable flag.");
        }

        if (enabled == 0) return ([], null);

        Vector3d ReadVector(int offset) => new(
            BinaryPrimitives.ReadDoubleLittleEndian(data.AsSpan(offset)),
            BinaryPrimitives.ReadDoubleLittleEndian(data.AsSpan(offset + 8)),
            BinaryPrimitives.ReadDoubleLittleEndian(data.AsSpan(offset + 16)));

        if (mode == 1)
        {
            var bounds = new BoundingBox3d(ReadVector(start + 656), ReadVector(start + 680));
            var xyz = ReadVector(start + 704);
            var rotation = new Quaterniond(xyz.X, xyz.Y, xyz.Z,
                BinaryPrimitives.ReadDoubleLittleEndian(data.AsSpan(start + 728)));
            if (!double.IsFinite(bounds.Min.LengthSquared) || !double.IsFinite(bounds.Max.LengthSquared) ||
                bounds.IsEmpty || !rotation.IsNormalized(0.01))
            {
                throw new InvalidDataException("Invalid saved-view section box.");
            }

            if (xyz.LengthSquared == 0) return ([], new NwcSectionBox(bounds));

            var center = bounds.Center;
            var unit = rotation.Normalized();
            var axis = new Vector3d(unit.X, unit.Y, unit.Z);
            var planes = new NwcSectionBox(bounds).ToSectionPlanes().Select(plane =>
            {
                var cross = Vector3d.Cross(axis, plane.Normal);
                var normal = plane.Normal + (cross * unit.W + Vector3d.Cross(axis, cross)) * 2;
                return plane with
                {
                    Normal = normal,
                    Distance = plane.Distance - Vector3d.Dot(plane.Normal, center) + Vector3d.Dot(normal, center),
                    Alignment = NwcSectionAlignment.Custom,
                };
            }).ToArray();
            return (planes, null);
        }

        var active = new List<NwcSectionPlane>();
        int slot = start + 108;
        for (int index = 0; index < 6; index++)
        {
            int state = ReadInt32(data, slot);
            int vectors = (slot + 15) & ~7;
            if (state == 1)
            {
                var point = ReadVector(vectors);
                var normal = ReadVector(vectors + 24);
                if (!double.IsFinite(point.LengthSquared) || !(Math.Abs(normal.LengthSquared - 1) < 0.01))
                {
                    throw new InvalidDataException("Invalid saved-view section plane.");
                }

                var alignment = ReadInt32(data, slot + 4) switch
                {
                    6 => NwcSectionAlignment.Top,
                    7 => NwcSectionAlignment.Bottom,
                    3 => NwcSectionAlignment.Front,
                    2 => NwcSectionAlignment.Back,
                    4 => NwcSectionAlignment.Left,
                    5 => NwcSectionAlignment.Right,
                    _ => NwcSectionAlignment.Custom,
                };
                normal = normal.Normalize();
                active.Add(new NwcSectionPlane(index, normal, Vector3d.Dot(point, normal), true, alignment));
            }

            slot = vectors + 72;
        }
        return (active, null);
    }

    internal static bool IsWritableName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Trim() != name)
        {
            return false;
        }

        var bytes = Encoding.UTF8.GetBytes(name);
        return bytes.Length >= MinNameBytes && bytes.Length <= MaxNameBytes &&
            DecodeString(bytes, 0, bytes.Length) == name && IsMeaningfulName(name);
    }

    private static string ExtractViewName(byte[] data, int tagOffset, int fallbackIndex)
    {
        int minBack = Math.Max(0, tagOffset - 350);
        string bestName = "";

        // Look backwards for length-prefixed strings
        for (int i = tagOffset - 4; i >= minBack; i--)
        {
            int len = ReadInt32(data, i);
            if (len >= MinNameBytes && len <= MaxNameBytes && i + 4 + len <= tagOffset)
            {
                string candidate = DecodeString(data, i + 4, len);
                if (!string.IsNullOrWhiteSpace(candidate) && IsMeaningfulName(candidate))
                {
                    bestName = candidate.Trim();
                    break;
                }
            }
        }

        return string.IsNullOrWhiteSpace(bestName) ? $"Viewpoint {fallbackIndex}" : bestName;
    }

    private static List<string> ExtractNearbyComments(byte[] data, int tagOffset)
    {
        var comments = new List<string>();
        int searchEnd = Math.Min(data.Length - 4, tagOffset + 500);

        for (int i = tagOffset + 96; i < searchEnd; i += 4)
        {
            int len = ReadInt32(data, i);
            if (len >= 3 && len <= 100 && i + 4 + len <= data.Length)
            {
                string candidate = DecodeString(data, i + 4, len).Trim();
                if (candidate.StartsWith('{') && candidate.EndsWith('}') && candidate.Length > 2)
                {
                    comments.Add(candidate);
                }
                else if (candidate.Contains("BIM", StringComparison.OrdinalIgnoreCase) ||
                         candidate.Contains("MEP", StringComparison.OrdinalIgnoreCase))
                {
                    comments.Add(candidate);
                }
            }
        }

        return comments;
    }

    /// <summary>Optional writer trailer after the fixed tag-517 record.</summary>
    private sealed record ViewpointExtension(
        double FieldOfView,
        double FarDistance,
        NwcCameraProjection Projection,
        Guid? Id,
        IReadOnlyList<string> Comments,
        IReadOnlyList<NwcSectionPlane> SectionPlanes,
        NwcSectionBox? SectionBox);

    private static ViewpointExtension? TryReadViewpointExtension(byte[] data, int offset, out int end)
    {
        end = offset;
        if (offset < 0 || offset + 8 > data.Length ||
            ReadInt32(data, offset) != ViewpointExtensionFormat.Magic)
        {
            return null;
        }

        int length = ReadInt32(data, offset + 4);
        long payloadStart = offset + 8L;
        long payloadEnd = payloadStart + length;
        if (length < 12 || payloadEnd > data.Length)
        {
            return null;
        }

        int p = (int)payloadStart;
        if (ReadInt32(data, p) != ViewpointExtensionFormat.Magic ||
            ReadInt32(data, p + 4) != ViewpointExtensionFormat.Version)
        {
            return null;
        }

        p += 8;
        if (!TryReadDouble(data, ref p, payloadEnd, out double fieldOfView) ||
            !TryReadDouble(data, ref p, payloadEnd, out double farDistance) ||
            !TryReadInt32(data, ref p, payloadEnd, out int projectionValue) ||
            !TryReadInt32(data, ref p, payloadEnd, out int hasId))
        {
            return null;
        }

        Guid? id = null;
        if (hasId != 0)
        {
            if (p + 16 > payloadEnd)
            {
                return null;
            }

            id = new Guid(data.AsSpan(p, 16));
            p += 16;
        }

        if (!TryReadInt32(data, ref p, payloadEnd, out int commentCount) || commentCount is < 0 or > ViewpointExtensionFormat.MaxComments)
        {
            return null;
        }

        var comments = new List<string>(commentCount);
        for (int i = 0; i < commentCount; i++)
        {
            if (!TryReadPaddedString(data, ref p, payloadEnd, out string comment))
            {
                return null;
            }

            comments.Add(comment);
        }

        if (!TryReadInt32(data, ref p, payloadEnd, out int planeCount) || planeCount is < 0 or > ViewpointExtensionFormat.MaxSectionPlanes)
        {
            return null;
        }

        var planes = new List<NwcSectionPlane>(planeCount);
        for (int i = 0; i < planeCount; i++)
        {
            if (!TryReadInt32(data, ref p, payloadEnd, out int index) ||
                !TryReadInt32(data, ref p, payloadEnd, out int enabled) ||
                !TryReadDouble(data, ref p, payloadEnd, out double nx) ||
                !TryReadDouble(data, ref p, payloadEnd, out double ny) ||
                !TryReadDouble(data, ref p, payloadEnd, out double nz) ||
                !TryReadDouble(data, ref p, payloadEnd, out double distance) ||
                !TryReadInt32(data, ref p, payloadEnd, out int alignment))
            {
                return null;
            }

            planes.Add(new NwcSectionPlane
            {
                PlaneIndex = index,
                IsEnabled = enabled != 0,
                Normal = new Vector3d(nx, ny, nz),
                Distance = distance,
                Alignment = Enum.IsDefined(typeof(NwcSectionAlignment), alignment)
                    ? (NwcSectionAlignment)alignment
                    : NwcSectionAlignment.Custom,
            });
        }

        if (!TryReadInt32(data, ref p, payloadEnd, out int hasBox))
        {
            return null;
        }

        NwcSectionBox? box = null;
        if (hasBox != 0)
        {
            if (!TryReadInt32(data, ref p, payloadEnd, out int boxEnabled) ||
                !TryReadDouble(data, ref p, payloadEnd, out double minX) ||
                !TryReadDouble(data, ref p, payloadEnd, out double minY) ||
                !TryReadDouble(data, ref p, payloadEnd, out double minZ) ||
                !TryReadDouble(data, ref p, payloadEnd, out double maxX) ||
                !TryReadDouble(data, ref p, payloadEnd, out double maxY) ||
                !TryReadDouble(data, ref p, payloadEnd, out double maxZ))
            {
                return null;
            }

            box = new NwcSectionBox(new BoundingBox3d(
                new Vector3d(minX, minY, minZ),
                new Vector3d(maxX, maxY, maxZ)), boxEnabled != 0);
        }

        end = (int)payloadEnd;
        return new ViewpointExtension(
            fieldOfView,
            farDistance,
            Enum.IsDefined(typeof(NwcCameraProjection), projectionValue)
                ? (NwcCameraProjection)projectionValue
                : NwcCameraProjection.Perspective,
            id,
            comments,
            planes,
            box);
    }

    private static bool TryReadInt32(byte[] data, ref int position, long end, out int value)
    {
        value = 0;
        if (position + 4 > end)
        {
            return false;
        }

        value = ReadInt32(data, position);
        position += 4;
        return true;
    }

    private static bool TryReadDouble(byte[] data, ref int position, long end, out double value)
    {
        value = 0;
        if (position + 8 > end)
        {
            return false;
        }

        value = BinaryPrimitives.ReadDoubleLittleEndian(data.AsSpan(position));
        position += 8;
        return true;
    }

    private static bool TryReadPaddedString(byte[] data, ref int position, long end, out string value)
    {
        value = string.Empty;
        if (position + 4 > end)
        {
            return false;
        }

        int length = ReadInt32(data, position);
        if (length < 0 || length > ViewpointExtensionFormat.MaxCommentBytes || position + 4L + length > end)
        {
            return false;
        }

        string text = Encoding.UTF8.GetString(data, position + 4, length);
        position += 4 + length;
        position += (4 - (length & 3)) & 3;
        if (position > end)
        {
            return false;
        }

        value = text;
        return true;
    }

    private static string DecodeString(byte[] data, int offset, int length)
    {
        if (length <= 0 || offset < 0 || offset + length > data.Length)
        {
            return string.Empty;
        }

        // Truncate at first null character if present
        int nullIdx = Array.IndexOf(data, (byte)0, offset, length);
        if (nullIdx >= 0)
        {
            length = nullIdx - offset;
            if (length <= 0) return string.Empty;
        }

        string result;
        // 1. UTF-8 first, validated without using an exception as control flow on untrusted bytes.
        if (Utf8.IsValid(data.AsSpan(offset, length)))
        {
            string utf8 = Encoding.UTF8.GetString(data, offset, length);
            if (utf8.All(c => !char.IsControl(c) || c is '\t' or '\n' or '\r'))
            {
                return Sanitize(utf8);
            }
        }

        // 2. Legacy 8-bit code page: Navisworks releases stored names as CP866 or CP1251 and the
        // section header does not say which. Decode both and keep the more plausible Cyrillic text;
        // CP866 was the previous unconditional choice, so it wins ties and wins whenever CP1251
        // has no Cyrillic letters at all (which is what an uppercase CP866 word looks like there).
        string cp866 = Encoding866.GetString(data, offset, length);
        string cp1251 = Encoding1251.GetString(data, offset, length);
        int cyrillic866 = CyrillicCount(cp866);
        int cyrillic1251 = CyrillicCount(cp1251);
        bool prefer1251 = cyrillic1251 > 0 && (cyrillic866 == 0 ||
            LegacyTextScore(cp1251) > LegacyTextScore(cp866) + 6);
        result = prefer1251 ? cp1251 : cp866;
        return Sanitize(result);
    }

    private static int CyrillicCount(string text)
    {
        int count = 0;
        foreach (char c in text)
        {
            if (c is >= '\u0400' and <= '\u04FF')
            {
                count++;
            }
        }

        return count;
    }

    /// <summary>
    /// Scores decoded legacy text: Russian letter frequencies plus penalties for box-drawing,
    /// symbol-noise and non-Russian Cyrillic letters that a wrong code page produces.
    /// </summary>
    private static double LegacyTextScore(string text)
    {
        double score = 0;
        bool atWordStart = true;
        bool wordHasLower = false;
        int innerUppercase = 0;

        void EndWord()
        {
            // A whole word in capitals is normal (УЗЕЛ, ХВС); only mixed case is evidence of a wrong
            // code page, so the penalty applies only when the word also has lowercase letters.
            if (wordHasLower)
            {
                score -= 6 * innerUppercase;
            }

            atWordStart = true;
            wordHasLower = false;
            innerUppercase = 0;
        }

        char previous = ' ';
        foreach (char raw in text)
        {
            char c = char.ToLowerInvariant(raw);
            char before = previous;
            previous = raw;
            if (c is >= 'а' and <= 'я')
            {
                score += RussianLetterFrequency(c);
                if (char.IsUpper(raw) && !atWordStart)
                {
                    innerUppercase++;
                }

                if (char.IsLower(raw))
                {
                    wordHasLower = true;
                }

                atWordStart = false;
            }
            else if (c == 'ё')
            {
                score += 0.2;
                atWordStart = false;
            }
            else if (c is 'і' or 'ї' or 'є' or 'ґ')
            {
                score += 0.1;
                atWordStart = false;
            }
            else if (c is >= '\u0400' and <= '\u04FF')
            {
                score -= 4;
                atWordStart = false;
            }
            else if (c is >= '\u2500' and <= '\u259F')
            {
                score -= 12;
                EndWord();
            }
            else if (c == '\u00B0' && !char.IsDigit(before))
            {
                // A degree sign is legitimate after a number ("45\u00B0"); elsewhere it is what CP1251
                // lowercase '\u0448' looks like when read as CP866.
                score -= 6;
                EndWord();
            }
            else if (c is '\u2219' or '\u00A4' or '\u00A9' or '\u00AE' or '\u00B7')
            {
                score -= 6;
                EndWord();
            }
            else if (c is '\u00A0' or '\u00AD' or '\uFFFD')
            {
                // CP866 lowercase letters land on NBSP and soft hyphen when read as CP1251.
                score -= 10;
                EndWord();
            }
            else if (c is (>= '\u0080' and <= '\u009F') or
                (>= '\u2018' and <= '\u201E') or (>= '\u2020' and <= '\u2026') or
                '\u2030' or '\u2039' or '\u203A' or '\u2122' or '\u20AC')
            {
                // Bytes 0x80-0x9F become punctuation or C1 controls in CP1251; a CP866 word
                // decoded this way must not look more plausible than the original.
                score -= 6;
                EndWord();
            }
            else if (char.IsLetter(c))
            {
                // Latin letters are equally plausible in either code page and carry no signal.
                score += 1;
                if (char.IsLower(raw))
                {
                    wordHasLower = true;
                }

                atWordStart = false;
            }
            else if (char.IsWhiteSpace(c) || char.IsPunctuation(c) || char.IsSymbol(c) || char.IsDigit(c))
            {
                EndWord();
            }
        }

        EndWord();
        return score;
    }

    private static double RussianLetterFrequency(char c) => c switch
    {
        'о' => 11.0,
        'е' => 8.5,
        'а' => 8.0,
        'и' => 7.4,
        'н' => 6.7,
        'т' => 6.3,
        'с' => 5.5,
        'р' => 4.7,
        'в' => 4.5,
        'л' => 4.4,
        'к' => 3.5,
        'м' => 3.2,
        'д' => 3.0,
        'п' => 2.8,
        'у' => 2.6,
        'я' => 2.0,
        'ы' => 1.9,
        'ь' => 1.7,
        'г' => 1.7,
        'з' => 1.7,
        'б' => 1.6,
        'ч' => 1.4,
        'й' => 1.2,
        'х' => 1.0,
        'ж' => 0.9,
        'ш' => 0.7,
        'ю' => 0.6,
        'ц' => 0.5,
        'щ' => 0.4,
        'э' => 0.3,
        'ф' => 0.3,
        'ъ' => 0.05,
        _ => 0.0,
    };

    private static string Sanitize(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var chars = text.Where(c => (c >= 0x20 && c <= 0xD7FF) || c == 0x09 || c == 0x0A || c == 0x0D || (c >= 0xE000 && c <= 0xFFFD)).ToArray();
        return new string(chars).Trim();
    }

    private static bool IsMeaningfulName(string text)
    {
        if (text.Length < 2) return false;
        if (text.All(c => c == '.' || c == ' ' || c == '-' || c == '_')) return false;

        // Ignore technical identifiers
        if (text.StartsWith("Lc", StringComparison.Ordinal) ||
            text.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    private static int ReadInt32(byte[] data, int offset) =>
        offset + 4 <= data.Length ? BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(offset)) : 0;
}
