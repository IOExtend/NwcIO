using NwcIO.Model;

namespace NwcIO.Internal.Parsing;

// Zero-subdivision entries still declare a primitive count in the fragment stream.
internal sealed record ParametricFragment(int StoredPrimitiveCount, BoundingBox3d SurfaceBounds, BoundingBox3d OuterBounds, bool IsDisk)
{
    public bool MatchesBounds(BoundingBox3d stored)
    {
        if (stored.IsEmpty)
        {
            return false;
        }

        if (SurfaceBounds.Min == SurfaceBounds.Max)
        {
            return stored == SurfaceBounds;
        }

        if (IsDisk)
        {
            // A disk has either tight bounds or the projection of its own square.
            return Fits(stored, SurfaceBounds, SurfaceBounds) || Fits(stored, OuterBounds, OuterBounds);
        }

        return Fits(stored, SurfaceBounds, OuterBounds);
    }

    private static bool Fits(BoundingBox3d stored, BoundingBox3d inner, BoundingBox3d outer) =>
        FitsAxis(stored.Min.X, stored.Max.X, inner.Min.X, inner.Max.X, outer.Min.X, outer.Max.X) &&
        FitsAxis(stored.Min.Y, stored.Max.Y, inner.Min.Y, inner.Max.Y, outer.Min.Y, outer.Max.Y) &&
        FitsAxis(stored.Min.Z, stored.Max.Z, inner.Min.Z, inner.Max.Z, outer.Min.Z, outer.Max.Z);

    private static bool FitsAxis(double min, double max, double innerMin, double innerMax, double outerMin, double outerMax)
    {
        // Fragment endpoints are float32. Scale the rounding allowance independently on each axis.
        double scale = Math.Max(Math.Abs(innerMin), Math.Abs(innerMax));
        double tolerance = Math.Max(8.0 * float.Epsilon, Math.ScaleB(scale, -20));
        return min <= innerMin + tolerance && max >= innerMax - tolerance &&
               min >= outerMin - tolerance && max <= outerMax + tolerance;
    }
}
