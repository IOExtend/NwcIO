using NwcIO.Model;

namespace NwcIO.Tests;

/// <summary>
/// Class 55 [i32 1][new 54: ambient R,G,B, diffuse R,G,B, specular 0,0,0, emissive 0,0,0, Shininess, Transparency] as 14 f32.
/// Flags replaces the flags word: the class-54 object is then written only for bit 1, and Overrides follow the asset slot.
/// </summary>
internal sealed record Look(float R, float G, float B, float Shininess, float Transparency,
    string? MaterialJson = null, int? SharedMaterial = null, bool EditedMaterial = false, int? Flags = null, int[]? Overrides = null);

/// <summary>One fragment: LinearPose writes the nine linear coefficients of a class-17 pose; TranslationOnly writes class 14, else S 1 writes class 15, else class 16. A new class 93 with bbox Min-(MaxX,MaxY,MaxZ), or a back-reference
/// to fragment SharesGeometryOf's. SharesPoseOf back-references an earlier pose. Look writes a new appearance;
/// null back-references fragment SharesLookOf's (fragment 0 writes Look(0,0,0,0,0)).</summary>
internal sealed record Frag(int Seq, Vector3d T, double S, int A, int B, int Rec = 0, float MaxZ = 0, int SharesGeometryOf = -1,
                            float MaxX = 1, float MaxY = 1, Look? Look = null, int SharesLookOf = 0, bool TranslationOnly = false,
                            int SharesPoseOf = -1, float[]? LinearPose = null, Vector3d Min = default);

/// <summary>Writes <c>LcOpNwdFragments</c> streams in the F1 layout (docs/format-notes.md §2.4).</summary>
internal static class SyntheticFragments
{
    public static byte[] Build(params Frag[] fragments)
    {
        var w = new LcGraphWriter();
        w.Int(fragments.Length);
        var poses = new int[fragments.Length];
        var appearance = new int[fragments.Length];
        var geometry = new int[fragments.Length];
        for (int k = 0; k < fragments.Length; k++)
        {
            var f = fragments[k];
            w.New(13);
            w.Double(1.0).Int(f.A).Int(f.B).Int(0).Int(f.Seq);
            if (f.SharesPoseOf >= 0)
            {
                poses[k] = poses[f.SharesPoseOf];
                w.Ref(poses[k]);
            }
            else if (f.LinearPose is { } linear)
            {
                poses[k] = w.New(17);
                for (int i = 0; i < linear.Length; i += 3)
                {
                    w.Float(linear[i]).Float(linear[i + 1]).Float(linear[i + 2]).Float(0);
                }

                w.Float(1).Double(f.T.X).Double(f.T.Y).Double(f.T.Z);
            }
            else
            {
                poses[k] = w.New(f.TranslationOnly ? 14 : f.S == 1 ? 15 : 16);
                w.Double(f.T.X).Double(f.T.Y).Double(f.T.Z);
                if (!f.TranslationOnly)
                {
                    w.Double(0).Double(0).Double(0).Double(1);
                    if (f.S != 1)
                    {
                        w.Double(f.S);
                    }
                }
            }

            var look = f.Look ?? (k == 0 ? new Look(0, 0, 0, 0, 0) : null);
            if (look is null)
            {
                appearance[k] = appearance[f.SharesLookOf];
                w.Ref(appearance[k]);
            }
            else
            {
                appearance[k] = w.New(55);
                int flags = look.Flags ?? (look.EditedMaterial ? 0x71 : look.MaterialJson is not null || look.SharedMaterial.HasValue ? 33 : 1);
                w.Int(flags);
                if ((flags & 1) != 0)
                {
                    w.New(54);
                    foreach (float v in (float[])[look.R, look.G, look.B, look.R, look.G, look.B, 0, 0, 0, 0, 0, 0, look.Shininess, look.Transparency])
                    {
                        w.Float(v);
                    }
                }

                if (look.SharedMaterial is { } index)
                {
                    w.Int(index);
                }
                else if (look.MaterialJson is { } json)
                {
                    w.New(185);
                    w.Str(json).Str(null).Int(0);
                }
                if (look.EditedMaterial) w.Int(0);
                foreach (int word in look.Overrides ?? [])
                {
                    w.Int(word);
                }
            }

            if (f.SharesGeometryOf >= 0)
            {
                geometry[k] = geometry[f.SharesGeometryOf];
                w.Ref(geometry[k]);
            }
            else
            {
                geometry[k] = w.New(93);
                w.Float((float)f.Min.X).Float((float)f.Min.Y).Float((float)f.Min.Z).Float(f.MaxX).Float(f.MaxY).Float(f.MaxZ);
                w.Double(0.5).Double(0.5).Double(0);
                w.Float(0).Int(7).Int(f.Rec);
            }
        }

        return w.ToArray();
    }
}
