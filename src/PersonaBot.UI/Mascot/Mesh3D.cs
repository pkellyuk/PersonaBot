using System.Numerics;

namespace PersonaBot.Mascot;

/// <summary>A triangle mesh: positions, a normal per position, and triangles as index triples (counter-clockwise from outside).</summary>
public sealed class Mesh3D
{
    public Mesh3D(Vector3[] positions, Vector3[] normals, int[] indices)
    {
        ArgumentNullException.ThrowIfNull(positions);
        ArgumentNullException.ThrowIfNull(normals);
        ArgumentNullException.ThrowIfNull(indices);
        if (positions.Length != normals.Length) throw new ArgumentException("Every position needs a normal.");
        if (indices.Length % 3 != 0) throw new ArgumentException("Indices come in threes.");
        Positions = positions;
        Normals = normals;
        Indices = indices;
    }

    public Vector3[] Positions { get; }
    public Vector3[] Normals { get; }
    public int[] Indices { get; }
    public int TriangleCount => Indices.Length / 3;
}

/// <summary>
/// The shapes the PersonaBot mascot is made of, as three.js makes them (the website's bot.html uses RoundedBoxGeometry,
/// CapsuleGeometry, SphereGeometry, TorusGeometry, ConeGeometry, CylinderGeometry, CircleGeometry and a triangle shape):
/// same parameters, centred on the origin, Y up, Z towards the viewer.
/// </summary>
public static class Shapes
{
    /// <summary>A box with rounded edges and corners (three.js RoundedBoxGeometry).</summary>
    public static Mesh3D RoundedBox(float width, float height, float depth, float radius, int segments = 4)
    {
        if (width <= 0 || height <= 0 || depth <= 0) throw new ArgumentOutOfRangeException(nameof(width), "A box needs a size.");
        radius = Math.Clamp(radius, 0, Math.Min(width, Math.Min(height, depth)) / 2 - 1e-4f);
        var half = new Vector3(width, height, depth) / 2;
        var inner = half - new Vector3(radius);
        // Each face is a grid; points near its edges are spaced along the rounded part, so corners stay round.
        var steps = Math.Max(2, segments) * 2 + 2;
        var positions = new List<Vector3>();
        var normals = new List<Vector3>();
        var indices = new List<int>();
        (Vector3 Normal, Vector3 U, Vector3 V)[] faces =
        [
            (Vector3.UnitX, -Vector3.UnitZ, Vector3.UnitY), (-Vector3.UnitX, Vector3.UnitZ, Vector3.UnitY),
            (Vector3.UnitY, Vector3.UnitX, -Vector3.UnitZ), (-Vector3.UnitY, Vector3.UnitX, Vector3.UnitZ),
            (Vector3.UnitZ, Vector3.UnitX, Vector3.UnitY), (-Vector3.UnitZ, -Vector3.UnitX, Vector3.UnitY)
        ];
        // Parameters along one side: dense at both ends (the rounding), then the flat middle.
        static float[] Ticks(int n)
        {
            var t = new float[n + 1];
            for (var i = 0; i <= n; i++) t[i] = -MathF.Cos(MathF.PI * i / n);
            return t;
        }
        var ticks = Ticks(steps);
        foreach (var (normal, u, v) in faces)
        {
            var start = positions.Count;
            for (var j = 0; j <= steps; j++)
            {
                for (var i = 0; i <= steps; i++)
                {
                    // A point on the face of the full box, then pushed onto the rounded surface.
                    // (Abs(normal): the -X, -Y and -Z faces sit at -half. Without it they landed on the +X, +Y and +Z sides,
                    // so every rounded part had no left, bottom or back, seen once the bot turned; 16 Nov 2026.)
                    var onBox = normal * Dot(half, Abs(normal)) + u * Dot(half, Abs(u)) * ticks[i] + v * Dot(half, Abs(v)) * ticks[j];
                    var core = Vector3.Clamp(onBox, -inner, inner);
                    var direction = onBox - core;
                    var n = direction.LengthSquared() > 1e-12f ? Vector3.Normalize(direction) : normal;
                    positions.Add(core + n * radius);
                    normals.Add(n);
                }
            }
            for (var j = 0; j < steps; j++)
            {
                for (var i = 0; i < steps; i++)
                {
                    var a = start + j * (steps + 1) + i;
                    var b = a + 1;
                    var c = a + steps + 1;
                    var d = c + 1;
                    indices.AddRange([a, b, d, a, d, c]);
                }
            }
        }
        return new Mesh3D([.. positions], [.. normals], [.. indices]);
    }

    private static float Dot(Vector3 a, Vector3 b) => Vector3.Dot(a, b);
    private static Vector3 Abs(Vector3 a) => Vector3.Abs(a);

    /// <summary>A sphere (three.js SphereGeometry).</summary>
    public static Mesh3D Sphere(float radius, int widthSegments = 24, int heightSegments = 16)
    {
        if (radius <= 0) throw new ArgumentOutOfRangeException(nameof(radius));
        return Lathe(heightSegments, widthSegments, (j, h) =>
        {
            var phi = MathF.PI * j / h;
            return (new Vector2(MathF.Sin(phi) * radius, MathF.Cos(phi) * radius), new Vector2(MathF.Sin(phi), MathF.Cos(phi)));
        });
    }

    /// <summary>A capsule along Y: a cylinder of <paramref name="length"/> with hemispheres on its ends (three.js CapsuleGeometry).</summary>
    public static Mesh3D Capsule(float radius, float length, int capSegments = 6, int radialSegments = 12)
    {
        if (radius <= 0 || length < 0) throw new ArgumentOutOfRangeException(nameof(radius));
        var rows = capSegments * 2 + 1;
        return Lathe(rows, radialSegments, (j, h) =>
        {
            // Top cap rows, the cylinder's one row, then the bottom cap.
            if (j <= capSegments)
            {
                var phi = MathF.PI / 2 * j / capSegments;
                return (new Vector2(MathF.Sin(phi) * radius, length / 2 + MathF.Cos(phi) * radius), new Vector2(MathF.Sin(phi), MathF.Cos(phi)));
            }
            var k = j - capSegments - 1;
            var phiBottom = MathF.PI / 2 + MathF.PI / 2 * k / capSegments;
            return (new Vector2(MathF.Sin(phiBottom) * radius, -length / 2 + MathF.Cos(phiBottom) * radius), new Vector2(MathF.Sin(phiBottom), MathF.Cos(phiBottom)));
        });
    }

    /// <summary>A surface of revolution about Y: <paramref name="profile"/> gives, for row j of h, the (radius, y) point and its (radial, y) normal.</summary>
    private static Mesh3D Lathe(int rows, int radialSegments, Func<int, int, (Vector2 Point, Vector2 Normal)> profile)
    {
        var positions = new List<Vector3>();
        var normals = new List<Vector3>();
        var indices = new List<int>();
        for (var j = 0; j <= rows; j++)
        {
            var (point, normal) = profile(j, rows);
            for (var i = 0; i <= radialSegments; i++)
            {
                var theta = 2 * MathF.PI * i / radialSegments;
                var (s, c) = (MathF.Sin(theta), MathF.Cos(theta));
                positions.Add(new Vector3(point.X * s, point.Y, point.X * c));
                var n = new Vector3(normal.X * s, normal.Y, normal.X * c);
                normals.Add(n.LengthSquared() > 1e-12f ? Vector3.Normalize(n) : Vector3.UnitY * MathF.Sign(normal.Y == 0 ? 1 : normal.Y));
            }
        }
        for (var j = 0; j < rows; j++)
        {
            for (var i = 0; i < radialSegments; i++)
            {
                var a = j * (radialSegments + 1) + i;
                var b = a + radialSegments + 1;
                indices.AddRange([a, b, a + 1, a + 1, b, b + 1]);
            }
        }
        return new Mesh3D([.. positions], [.. normals], [.. indices]);
    }

    /// <summary>A cylinder (or cone frustum) along Y, with caps (three.js CylinderGeometry).</summary>
    public static Mesh3D Cylinder(float radiusTop, float radiusBottom, float height, int radialSegments = 12)
    {
        if (height <= 0 || radiusTop < 0 || radiusBottom < 0) throw new ArgumentOutOfRangeException(nameof(height));
        var positions = new List<Vector3>();
        var normals = new List<Vector3>();
        var indices = new List<int>();
        var slope = (radiusBottom - radiusTop) / height;
        for (var j = 0; j <= 1; j++)
        {
            var y = height / 2 - j * height;
            var r = j == 0 ? radiusTop : radiusBottom;
            for (var i = 0; i <= radialSegments; i++)
            {
                var theta = 2 * MathF.PI * i / radialSegments;
                var (s, c) = (MathF.Sin(theta), MathF.Cos(theta));
                positions.Add(new Vector3(r * s, y, r * c));
                normals.Add(Vector3.Normalize(new Vector3(s, slope, c)));
            }
        }
        for (var i = 0; i < radialSegments; i++) indices.AddRange([i, i + radialSegments + 1, i + 1, i + 1, i + radialSegments + 1, i + radialSegments + 2]);
        foreach (var top in new[] { true, false })
        {
            var r = top ? radiusTop : radiusBottom;
            if (r <= 0) continue;
            var y = top ? height / 2 : -height / 2;
            var n = top ? Vector3.UnitY : -Vector3.UnitY;
            var centre = positions.Count;
            positions.Add(new Vector3(0, y, 0)); normals.Add(n);
            for (var i = 0; i <= radialSegments; i++)
            {
                var theta = 2 * MathF.PI * i / radialSegments;
                positions.Add(new Vector3(r * MathF.Sin(theta), y, r * MathF.Cos(theta))); normals.Add(n);
            }
            for (var i = 0; i < radialSegments; i++)
            {
                if (top) indices.AddRange([centre, centre + 1 + i, centre + 2 + i]);
                else indices.AddRange([centre, centre + 2 + i, centre + 1 + i]);
            }
        }
        return new Mesh3D([.. positions], [.. normals], [.. indices]);
    }

    /// <summary>A cone along Y, point up (three.js ConeGeometry).</summary>
    public static Mesh3D Cone(float radius, float height, int radialSegments = 12) => Cylinder(0, radius, height, radialSegments);

    /// <summary>A torus in the XY plane, or an arc of one from angle 0 (three.js TorusGeometry).</summary>
    public static Mesh3D Torus(float radius, float tube, int radialSegments = 8, int tubularSegments = 24, float arc = MathF.PI * 2)
    {
        if (radius <= 0 || tube <= 0) throw new ArgumentOutOfRangeException(nameof(radius));
        var positions = new List<Vector3>();
        var normals = new List<Vector3>();
        var indices = new List<int>();
        for (var j = 0; j <= radialSegments; j++)
        {
            for (var i = 0; i <= tubularSegments; i++)
            {
                var u = i / (float)tubularSegments * arc;
                var v = j / (float)radialSegments * MathF.PI * 2;
                var centre = new Vector3(radius * MathF.Cos(u), radius * MathF.Sin(u), 0);
                var p = new Vector3((radius + tube * MathF.Cos(v)) * MathF.Cos(u), (radius + tube * MathF.Cos(v)) * MathF.Sin(u), tube * MathF.Sin(v));
                positions.Add(p);
                normals.Add(Vector3.Normalize(p - centre));
            }
        }
        for (var j = 1; j <= radialSegments; j++)
        {
            for (var i = 1; i <= tubularSegments; i++)
            {
                var a = (tubularSegments + 1) * j + i - 1;
                var b = (tubularSegments + 1) * (j - 1) + i - 1;
                var c = (tubularSegments + 1) * (j - 1) + i;
                var d = (tubularSegments + 1) * j + i;
                indices.AddRange([a, b, d, b, c, d]);
            }
        }
        return new Mesh3D([.. positions], [.. normals], [.. indices]);
    }

    /// <summary>A box with flat faces (three.js BoxGeometry).</summary>
    public static Mesh3D Box(float width, float height, float depth)
    {
        var half = new Vector3(width, height, depth) / 2;
        var positions = new List<Vector3>();
        var normals = new List<Vector3>();
        var indices = new List<int>();
        (Vector3 N, Vector3 U, Vector3 V)[] faces =
        [
            (Vector3.UnitX, -Vector3.UnitZ, Vector3.UnitY), (-Vector3.UnitX, Vector3.UnitZ, Vector3.UnitY),
            (Vector3.UnitY, Vector3.UnitX, -Vector3.UnitZ), (-Vector3.UnitY, Vector3.UnitX, Vector3.UnitZ),
            (Vector3.UnitZ, Vector3.UnitX, Vector3.UnitY), (-Vector3.UnitZ, -Vector3.UnitX, Vector3.UnitY)
        ];
        foreach (var (n, u, v) in faces)
        {
            var s = positions.Count;
            var centre = n * Vector3.Dot(half, Vector3.Abs(n));
            var du = u * Vector3.Dot(half, Vector3.Abs(u));
            var dv = v * Vector3.Dot(half, Vector3.Abs(v));
            positions.AddRange([centre - du - dv, centre + du - dv, centre + du + dv, centre - du + dv]);
            normals.AddRange([n, n, n, n]);
            indices.AddRange([s, s + 1, s + 2, s, s + 2, s + 3]);
        }
        return new Mesh3D([.. positions], [.. normals], [.. indices]);
    }

    /// <summary>A flat disc facing +Z (three.js CircleGeometry).</summary>
    public static Mesh3D Circle(float radius, int segments = 24)
    {
        var positions = new List<Vector3> { Vector3.Zero };
        var normals = new List<Vector3> { Vector3.UnitZ };
        var indices = new List<int>();
        for (var i = 0; i <= segments; i++)
        {
            var t = 2 * MathF.PI * i / segments;
            positions.Add(new Vector3(radius * MathF.Cos(t), radius * MathF.Sin(t), 0));
            normals.Add(Vector3.UnitZ);
        }
        for (var i = 1; i <= segments; i++) indices.AddRange([0, i, i + 1]);
        return new Mesh3D([.. positions], [.. normals], [.. indices]);
    }

    /// <summary>
    /// A flat rounded rectangle facing +Z, as a grid of small triangles (<paramref name="columns"/> × <paramref name="rows"/>):
    /// grid points outside the rounded corners are pulled in onto them. Small triangles sort by depth far better than a
    /// few big ones, which matters for a panel lying on a curved surface (the bot's face screen on its head).
    /// </summary>
    public static Mesh3D Panel(float width, float height, float radius, int columns = 12, int rows = 9)
    {
        if (width <= 0 || height <= 0 || radius < 0 || radius > Math.Min(width, height) / 2) throw new ArgumentOutOfRangeException(nameof(radius));
        if (columns < 1 || rows < 1) throw new ArgumentOutOfRangeException(nameof(columns));
        var positions = new List<Vector3>();
        var normals = new List<Vector3>();
        var indices = new List<int>();
        var innerX = width / 2 - radius;
        var innerY = height / 2 - radius;
        for (var j = 0; j <= rows; j++)
        {
            for (var i = 0; i <= columns; i++)
            {
                var p = new Vector2(-width / 2 + width * i / columns, -height / 2 + height * j / rows);
                // Outside the inner rectangle by more than the radius (a corner): onto the corner's arc.
                var inner = new Vector2(Math.Clamp(p.X, -innerX, innerX), Math.Clamp(p.Y, -innerY, innerY));
                var offset = p - inner;
                if (offset.Length() > radius) p = inner + Vector2.Normalize(offset) * radius;
                positions.Add(new Vector3(p, 0));
                normals.Add(Vector3.UnitZ);
            }
        }
        for (var j = 0; j < rows; j++)
        {
            for (var i = 0; i < columns; i++)
            {
                int a = j * (columns + 1) + i, b = a + 1, c = a + columns + 1, d = c + 1;
                indices.AddRange([a, b, d, a, d, c]);
            }
        }
        return new Mesh3D([.. positions], [.. normals], [.. indices]);
    }

    /// <summary>A flat triangle facing +Z through three points in the XY plane (a three.js ShapeGeometry of one triangle).</summary>
    public static Mesh3D Triangle(Vector2 a, Vector2 b, Vector2 c)
    {
        var positions = new[] { new Vector3(a, 0), new Vector3(b, 0), new Vector3(c, 0) };
        // Counter-clockwise seen from +Z.
        var ccw = (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X) > 0;
        return new Mesh3D(positions, [Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ], ccw ? [0, 1, 2] : [0, 2, 1]);
    }
}
