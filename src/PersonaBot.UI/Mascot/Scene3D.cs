using System.Numerics;

namespace PersonaBot.Mascot;

/// <summary>
/// How a part looks, after the website's two materials: glossy plastic (MeshPhysicalMaterial, roughness 0.38, clearcoat
/// 0.7) and glowing parts (an emissive colour). Colours are sRGB hex, as in bot.html.
/// </summary>
/// <param name="DepthBias">
/// How much nearer (in model units) its triangles sort than they are: for details lying on a surface (the face screen on
/// the head, the eyes on the screen), so the painter's sort never puts the surface over them when the bot turns.
/// </param>
public sealed record Material3D(uint Color, float Emissive = 0, float Gloss = 0.7f, float Roughness = 0.38f, float Opacity = 1, bool Unlit = false, float DepthBias = 0)
{
    public static Material3D Plastic(uint color) => new(color);
    public static Material3D Glow(uint color, float intensity) => new(color, Emissive: intensity, Gloss: 0.2f);
    public static Material3D Matte(uint color, float roughness = 0.6f) => new(color, Gloss: 0.1f, Roughness: roughness);
    public static Material3D Flat(uint color, float opacity = 1) => new(color, Gloss: 0, Opacity: opacity, Unlit: true);
}

/// <summary>A part of the model: a transform relative to its parent, and optionally a mesh with a material.</summary>
public sealed class Node3D
{
    public Node3D(string name, Mesh3D? mesh = null, Material3D? material = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        Name = name;
        Mesh = mesh;
        Material = material;
    }

    public string Name { get; }
    public Mesh3D? Mesh { get; }
    public Material3D? Material { get; set; }
    public Vector3 Position { get; set; }
    /// <summary>Euler angles in radians, applied X, then Y, then Z (three.js's default order).</summary>
    public Vector3 Rotation { get; set; }
    public Vector3 Scale { get; set; } = Vector3.One;
    public bool Visible { get; set; } = true;
    public List<Node3D> Children { get; } = [];

    public Node3D Add(Node3D child)
    {
        ArgumentNullException.ThrowIfNull(child);
        Children.Add(child);
        return child;
    }

    /// <summary>
    /// The transform from this part's space to its parent's, as three.js composes it: scale, then rotation, then position.
    /// three.js's default "XYZ" Euler order is the matrix Rx·Ry·Rz for column vectors, so a point turns about Z first,
    /// then Y, then X; System.Numerics uses row vectors, so that is RotZ·RotY·RotX here.
    /// </summary>
    public Matrix4x4 Local =>
        Matrix4x4.CreateScale(Scale)
        * (Orientation is { } q ? Matrix4x4.CreateFromQuaternion(q) : Matrix4x4.CreateRotationZ(Rotation.Z) * Matrix4x4.CreateRotationY(Rotation.Y) * Matrix4x4.CreateRotationX(Rotation.X))
        * Matrix4x4.CreateTranslation(Position);

    /// <summary>An exact orientation that, when set, is used instead of <see cref="Rotation"/> (an arm pointing somewhere).</summary>
    public Quaternion? Orientation { get; set; }

    /// <summary>The rotation that turns direction <paramref name="from"/> onto <paramref name="to"/> (both non-zero).</summary>
    public static Quaternion Between(Vector3 from, Vector3 to)
    {
        var a = Vector3.Normalize(from);
        var b = Vector3.Normalize(to);
        var dot = Vector3.Dot(a, b);
        if (dot > 0.99999f) return Quaternion.Identity;
        if (dot < -0.99999f)
        {
            // Opposite: half a turn about any axis at right angles to them.
            var axis = Vector3.Cross(a, Vector3.UnitX);
            if (axis.LengthSquared() < 1e-6f) axis = Vector3.Cross(a, Vector3.UnitZ);
            return Quaternion.CreateFromAxisAngle(Vector3.Normalize(axis), MathF.PI);
        }
        return Quaternion.Normalize(Quaternion.CreateFromAxisAngle(Vector3.Normalize(Vector3.Cross(a, b)), MathF.Acos(dot)));
    }

    /// <summary>Visits every visible part with its transform to world space.</summary>
    public void Walk(Matrix4x4 parent, Action<Node3D, Matrix4x4> visit)
    {
        ArgumentNullException.ThrowIfNull(visit);
        if (!Visible) return;
        var world = Local * parent;
        visit(this, world);
        foreach (var child in Children) child.Walk(world, visit);
    }

    /// <summary>A named part anywhere below this one, or null.</summary>
    public Node3D? Find(string name)
    {
        if (Name == name) return this;
        foreach (var child in Children)
            if (child.Find(name) is { } found) return found;
        return null;
    }
}
