using System.Numerics;

namespace CodeWalker.RpfExplorer.WpfPrototype;

// Positions stay in GTA metres. CodeWalker already resolves the different
// rotation conventions of CEntityDef, CMloInstanceDef and their children.
internal readonly struct StudioPlacement
{
    private readonly Matrix4x4 positions, normals;
    internal StudioPlacement(Vector3 scale, Quaternion orientation, Vector3 position)
    {
        if (scale.X == 0) scale.X = 1;
        if (scale.Y == 0) scale.Y = 1;
        if (scale.Z == 0) scale.Z = 1;
        var rotation = orientation.LengthSquared() > 1e-10f
            ? Quaternion.Normalize(orientation) : Quaternion.Identity;
        var axes = new Matrix4x4(1,0,0,0, 0,0,-1,0, 0,1,0,0, 0,0,0,1);
        positions = Matrix4x4.CreateScale(scale) * Matrix4x4.CreateFromQuaternion(rotation)
            * Matrix4x4.CreateTranslation(position) * axes;
        Matrix4x4.Invert(positions, out var inverse);
        normals = Matrix4x4.Transpose(inverse);
    }

    internal Vector3 Point(Vector3 point) => Vector3.Transform(point, positions);
    internal Vector3 Normal(Vector3 normal)
    {
        var n = Vector3.TransformNormal(normal, normals);
        return n.LengthSquared() > 1e-12f ? Vector3.Normalize(n) : Vector3.UnitY;
    }
}
