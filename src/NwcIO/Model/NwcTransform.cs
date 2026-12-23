namespace NwcIO.Model;

/// <summary>
/// A 3D spatial transformation (pose, translation, rotation quaternion and bounding box)
/// parsed from Navisworks <c>Transforms</c> streams.
/// </summary>
public sealed class NwcTransform
{
    public required int Id { get; init; }

    /// <summary>Translation in 3D world space (typically in millimeters or document units).</summary>
    public Vector3d Translation { get; init; } = Vector3d.Zero;

    /// <summary>Unit rotation quaternion (X, Y, Z, W).</summary>
    public Quaterniond Rotation { get; init; } = Quaterniond.Identity;

    /// <summary>Axis-aligned bounding box of the element geometry in local space.</summary>
    public BoundingBox3d? BoundingBox { get; init; }

    /// <summary>
    /// Uniform scale applied before the rotation: world = Scale·R(Rotation)·v + Translation.
    /// A negative value mirrors; world-space consumers must reverse triangle winding.
    /// For a parsed general affine transform, this value carries the orientation sign. Use <see cref="Matrix"/>
    /// or <see cref="ToMatrix4x4"/> for the full transform.
    /// </summary>
    public double Scale { get; init; } = 1.0;

    /// <summary>
    /// Explicit 4x4 affine transformation matrix in row-major order (16 doubles).
    /// Used for general affine transforms that cannot be decomposed into uniform
    /// <see cref="Scale"/> and <see cref="Rotation"/> (such as non-uniform scale, shear, or singular matrices).
    /// </summary>
    public double[]? Matrix { get; init; }

    /// <summary>
    /// Indicates whether this transformation is uniform (represented purely by
    /// <see cref="Scale"/>, <see cref="Rotation"/>, and <see cref="Translation"/>).
    /// </summary>
    public bool IsUniform => Matrix is null;

    /// <summary>
    /// Returns a new array containing the 4x4 affine transformation matrix in row-major order. The upper 3x3 block is
    /// <see cref="Scale"/>·R, where R is the rotation matrix of <see cref="Rotation"/> (entries shown as R),
    /// or <see cref="Matrix"/> if specified:
    /// <code>
    /// [ R00, R01, R02, 0 ]
    /// [ R10, R11, R12, 0 ]
    /// [ R20, R21, R22, 0 ]
    /// [ Tx,  Ty,  Tz,  1 ]
    /// </code>
    /// </summary>
    public double[] ToMatrix4x4()
    {
        var result = new double[16];
        CopyMatrixTo(result);
        return result;
    }

    /// <summary>
    /// Writes the same row-major affine transform as <see cref="ToMatrix4x4"/> to a caller-provided span.
    /// Elements after the first 16 are left unchanged.
    /// </summary>
    /// <param name="destination">The span to write to, with room for at least 16 doubles.</param>
    /// <exception cref="ArgumentException"><paramref name="destination"/> has fewer than 16 elements.</exception>
    public void CopyMatrixTo(Span<double> destination)
    {
        if (destination.Length < 16)
        {
            throw new ArgumentException("The destination must hold at least 16 doubles.", nameof(destination));
        }

        if (Matrix is { Length: 16 } m)
        {
            m.AsSpan().CopyTo(destination);
            return;
        }

        // The formulas below assume a unit quaternion; a non-unit Rotation must not
        // scale or shear the result, so normalize first (zero falls back to identity).
        Quaterniond r = Rotation.Normalized();
        double x = r.X;
        double y = r.Y;
        double z = r.Z;
        double w = r.W;

        double xx = x * x;
        double yy = y * y;
        double zz = z * z;
        double xy = x * y;
        double xz = x * z;
        double yz = y * z;
        double wx = w * x;
        double wy = w * y;
        double wz = w * z;
        double s = Scale;

        destination[0] = s * (1.0 - 2.0 * (yy + zz));
        destination[1] = s * (2.0 * (xy + wz));
        destination[2] = s * (2.0 * (xz - wy));
        destination[3] = 0.0;
        destination[4] = s * (2.0 * (xy - wz));
        destination[5] = s * (1.0 - 2.0 * (xx + zz));
        destination[6] = s * (2.0 * (yz + wx));
        destination[7] = 0.0;
        destination[8] = s * (2.0 * (xz + wy));
        destination[9] = s * (2.0 * (yz - wx));
        destination[10] = s * (1.0 - 2.0 * (xx + yy));
        destination[11] = 0.0;
        destination[12] = Translation.X;
        destination[13] = Translation.Y;
        destination[14] = Translation.Z;
        destination[15] = 1.0;
    }
}
