using NwcIO.Model;

namespace NwcIO.Internal.Parsing;

// Zero-subdivision entries still declare a primitive count in the fragment stream.
internal sealed record ParametricFragment(int StoredPrimitiveCount, BoundingBox3d SurfaceBounds, BoundingBox3d OuterBounds,
    Vector3d ProjectedRadius, double Radius, bool IsDisk, NwcRoundGeometry? RoundGeometry = null)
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

    private bool Fits(BoundingBox3d stored, BoundingBox3d inner, BoundingBox3d outer) =>
        FitsAxis(stored.Min.X, stored.Max.X, inner.Min.X, inner.Max.X, outer.Min.X, outer.Max.X, ProjectedRadius.X) &&
        FitsAxis(stored.Min.Y, stored.Max.Y, inner.Min.Y, inner.Max.Y, outer.Min.Y, outer.Max.Y, ProjectedRadius.Y) &&
        FitsAxis(stored.Min.Z, stored.Max.Z, inner.Min.Z, inner.Max.Z, outer.Min.Z, outer.Max.Z, ProjectedRadius.Z);

    private bool FitsAxis(double min, double max, double innerMin, double innerMax, double outerMin, double outerMax, double projectedRadius)
    {
        // Near an orthogonal direction, rounding the float32 frame can erase a small
        // projection. Bound that allowance by both the projection on this axis and
        // one float32 rounding unit of a unit direction scaled by the source radius.
        double frameTolerance = Math.Min(projectedRadius, Math.ScaleB(Radius, -24));
        if (!IsDisk)
        {
            // A nearly axial cylinder can have a rounded end near zero on an axis
            // where the projected radius is itself too small to cover the roundoff.
            frameTolerance = Math.Max(frameTolerance, Math.ScaleB(Radius, -42));
        }

        double Tolerance(double bound) => Math.Max(frameTolerance, Math.Max(8.0 * float.Epsilon,
            Math.ScaleB(Math.Max(Math.Abs(bound), projectedRadius), -20)));

        return min <= innerMin + Tolerance(innerMin) && max >= innerMax - Tolerance(innerMax) &&
               min >= outerMin - Tolerance(outerMin) && max <= outerMax + Tolerance(outerMax);
    }
}
