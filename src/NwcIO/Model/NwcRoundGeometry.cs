namespace NwcIO.Model;

/// <summary>Source parameters of a disk or open cylinder side in mesh-local coordinates.</summary>
/// <param name="IsDisk">True for a disk and false for a cylinder side.</param>
/// <param name="Start">Center of the disk or of the first cylinder rim.</param>
/// <param name="End">Center of the second cylinder rim, or <paramref name="Start"/> for a disk.</param>
/// <param name="U">First radial basis vector as stored in the geometry record.</param>
/// <param name="V">Second radial basis vector as stored in the geometry record.</param>
/// <param name="Radius">Radius in local length units.</param>
public sealed record NwcRoundGeometry(bool IsDisk, Vector3d Start, Vector3d End, Vector3d U, Vector3d V, double Radius);
