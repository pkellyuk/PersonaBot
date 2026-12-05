using System.Diagnostics;
using System.Globalization;
using System.Numerics;

namespace PersonaBot.Mascot;

/// <summary>The bot's face: open eyes, happy arcs, squeezed "&gt; &lt;" (as on the website), and surprised.</summary>
public enum MascotFace { Open, Happy, Squeeze, Surprised }

/// <summary>
/// Which persona the bot is dressed as, from its avatar (personabot-website/brand-src/make_brand.py, avatar()): the
/// Website Tester's magnifying glass and squint, the Researcher's glasses and book, the Admin Helper's headset and
/// clipboard, the Coder's prompt eyes and &lt;/&gt; badge, the Accountant's waistcoat, bowtie, monocle and calculator,
/// and a made-up persona's sparkle eyes and "+" badge.
/// </summary>
public enum MascotOutfit { Accountant, WebsiteTester, Researcher, AdminHelper, Coder, YourOwn, Manager }

/// <summary>
/// The PersonaBot mascot as a 3D model, built from the website's bot.html (same shapes, sizes, positions and colours),
/// with a jetpack on its back. About 2.6 units tall, feet at the origin, facing +Z. Its parts can be posed: the body
/// leans at the hips, the head turns, each arm swings from its shoulder, the legs from the hips, and the jetpack's
/// flames grow with thrust. Each persona has its own colours and props (<see cref="MascotOutfit"/>).
/// </summary>
public sealed class MascotModel
{
    // bot.html's palette (the Accountant's).
    public const uint Teal = 0x14B8A6, TealHead = 0x1FC2B0, TealDark = 0x0E8C7E, TealLeg = 0x0B6B61, Light = 0xB6F4EC;
    public const uint Suit = 0x0F2E2B, Shirt = 0xE6FFFB;
    public const float ArmLength = 0.46f;

    /// <summary>
    /// A persona's colours: body, head (a little lighter), arms and ears (darker), legs (darker still), the glowing
    /// parts, and its dark trim. Derived from its colour the way the brand script shades the avatars.
    /// </summary>
    public readonly record struct Palette(uint Body, uint Head, uint Limb, uint Leg, uint Glow, uint Trim)
    {
        public static readonly Palette Accountant = new(Teal, TealHead, TealDark, TealLeg, Light, Suit);

        /// <summary>The palette for a persona colour; <paramref name="glow"/> defaults to a pale tint of it.</summary>
        public static Palette From(uint colour, uint? glow = null) =>
            new(colour, Shade(colour, 0.08f), Shade(colour, -0.24f), Shade(colour, -0.42f), glow ?? Shade(colour, 0.72f), Shade(colour, -0.78f));
    }

    /// <summary>The brand's persona colours and glows (make_brand.py PERSONAS: base and light).</summary>
    public static Palette PaletteFor(MascotOutfit outfit) => outfit switch
    {
        MascotOutfit.Accountant => Palette.Accountant,
        MascotOutfit.WebsiteTester => Palette.From(0xF5B21B, 0xFFE7A0),
        MascotOutfit.Researcher => Palette.From(0x4F8CFF, 0xCFE0FF),
        MascotOutfit.AdminHelper => Palette.From(0x22C98F, 0xBFF7DF),
        MascotOutfit.Coder => Palette.From(0x9B7BFA, 0xE2D8FF),
        MascotOutfit.Manager => new(0x171A22, 0x222632, 0x191D27, 0x11141D, 0xF4D18A, 0x080A10),
        _ => Palette.From(0xF472B6, 0xFFD3EA)
    };

    /// <summary>The outfit for a persona's avatar key ("website-tester", "accountant"…); a made-up persona's for others.</summary>
    public static MascotOutfit OutfitFor(string? avatar) => avatar switch
    {
        "accountant" => MascotOutfit.Accountant,
        "website-tester" => MascotOutfit.WebsiteTester,
        "researcher" => MascotOutfit.Researcher,
        "admin-helper" => MascotOutfit.AdminHelper,
        "coder" => MascotOutfit.Coder,
        "manager" => MascotOutfit.Manager,
        _ => MascotOutfit.YourOwn
    };

    /// <summary>A "#RRGGBB" colour as a number, or null if it isn't one.</summary>
    public static uint? ParseColour(string? hex)
    {
        if (hex is not { Length: 7 } || hex[0] != '#') return null;
        return uint.TryParse(hex.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    /// <summary>Lightens (amount &gt; 0) or darkens (amount &lt; 0) a colour, as make_brand.py's shade() does.</summary>
    public static uint Shade(uint colour, float amount)
    {
        uint Channel(int shift)
        {
            var c = (colour >> shift) & 0xFF;
            var v = amount < 0 ? c * (1 + amount) : c + (255 - c) * amount;
            return (uint)Math.Clamp((int)v, 0, 255) << shift;
        }
        return Channel(16) | Channel(8) | Channel(0);
    }

    public MascotOutfit Outfit { get; }
    public Palette Colours { get; }
    public Node3D Root { get; } = new("bot");
    public Node3D Body { get; }
    public Node3D Neck { get; }
    public Node3D Head { get; }
    public Node3D ArmLeft { get; }
    public Node3D ArmRight { get; }
    public Node3D HipLeft { get; }
    public Node3D HipRight { get; }
    public Node3D Antenna { get; }
    public Node3D FlameLeft { get; }
    public Node3D FlameRight { get; }

    private readonly Node3D[] _eyes = new Node3D[2];
    private readonly Node3D[] _happy = new Node3D[2];
    private readonly Node3D[] _squeeze = new Node3D[2];
    private readonly Node3D _smile;
    private readonly Node3D _mouthO;

    /// <param name="outfit">Which persona it's dressed as.</param>
    /// <param name="colour">The persona's own colour, or null for the outfit's brand colour.</param>
    /// <param name="matchPersonaColour">Use the given colour even for a built-in outfit.</param>
    public MascotModel(MascotOutfit outfit = MascotOutfit.Accountant, uint? colour = null, bool matchPersonaColour = false)
    {
        var watch = Stopwatch.StartNew();
        Outfit = outfit;
        var brand = PaletteFor(outfit);
        Colours = colour is { } own && (outfit == MascotOutfit.YourOwn || matchPersonaColour && own != brand.Body)
            ? Palette.From(own) : brand;
        var c = Colours;
        var plasticLeg = Material3D.Plastic(c.Leg);
        var plasticTrim = Material3D.Plastic(c.Trim);
        var plasticLimb = Material3D.Plastic(c.Limb);
        // The face's features sort in front of the face screen they sit on, which sorts in front of the head.
        var eye = Material3D.Glow(c.Glow, 1.15f) with { DepthBias = 0.18f };

        // Legs: capsule shins on hip joints, rounded-box feet.
        var hips = new Node3D[2];
        foreach (var (side, index) in new[] { (-1f, 0), (1f, 1) })
        {
            var hip = Root.Add(new Node3D(side < 0 ? "hip-left" : "hip-right") { Position = new Vector3(side * 0.2f, 0.42f, 0) });
            hip.Add(new Node3D("leg", Shapes.Capsule(0.11f, 0.18f, 6, 12), plasticLeg) { Position = new Vector3(0, -0.18f, 0) });
            hip.Add(new Node3D("foot", Shapes.RoundedBox(0.3f, 0.14f, 0.38f, 0.07f, 4), plasticTrim) { Position = new Vector3(0, -0.35f, 0.06f) });
            hips[index] = hip;
        }
        HipLeft = hips[0];
        HipRight = hips[1];

        // Body: pivots at the hips.
        Body = Root.Add(new Node3D("body") { Position = new Vector3(0, 0.42f, 0) });
        var torso = Material3D.Plastic(c.Body);
        if (outfit == MascotOutfit.Manager) torso = torso with { Gloss = 0.9f, Roughness = 0.2f };
        Body.Add(new Node3D("torso", Shapes.RoundedBox(0.86f, 0.74f, 0.62f, 0.24f, 6), torso) { Position = new Vector3(0, 0.37f, 0) });

        // The jetpack: two tanks on a back plate, nozzles below, flames that grow with thrust.
        var pack = Body.Add(new Node3D("jetpack") { Position = new Vector3(0, 0.36f, -0.36f) });
        pack.Add(new Node3D("plate", Shapes.RoundedBox(0.56f, 0.5f, 0.1f, 0.05f, 3), plasticTrim));
        var tank = Material3D.Plastic(0xC9D4E2) with { Roughness = 0.25f, Gloss = 0.9f };
        var flames = new Node3D[2];
        foreach (var (side, index) in new[] { (-1f, 0), (1f, 1) })
        {
            var holder = pack.Add(new Node3D("tank-holder") { Position = new Vector3(side * 0.15f, 0, -0.1f) });
            holder.Add(new Node3D("tank", Shapes.Capsule(0.1f, 0.3f, 5, 14), tank));
            holder.Add(new Node3D("band", Shapes.Cylinder(0.106f, 0.106f, 0.06f, 14), plasticLimb) { Position = new Vector3(0, 0.08f, 0) });
            holder.Add(new Node3D("nozzle", Shapes.Cylinder(0.06f, 0.09f, 0.1f, 12), Material3D.Plastic(0x3A4458)) { Position = new Vector3(0, -0.29f, 0) });
            var flame = holder.Add(new Node3D(side < 0 ? "flame-left" : "flame-right") { Position = new Vector3(0, -0.34f, 0) });
            // An outer flame and a hot core, pointing down, long enough to show below the feet from the front.
            flame.Add(new Node3D("flame-outer", Shapes.Cone(0.08f, 0.5f, 12), new Material3D(0xFF8A3D, Emissive: 1.6f, Gloss: 0, Opacity: 0.9f)) { Position = new Vector3(0, -0.25f, 0), Rotation = new Vector3(MathF.PI, 0, 0) });
            flame.Add(new Node3D("flame-core", Shapes.Cone(0.045f, 0.3f, 10), new Material3D(0xFFF1B8, Emissive: 2.2f, Gloss: 0)) { Position = new Vector3(0, -0.15f, 0), Rotation = new Vector3(MathF.PI, 0, 0) });
            flames[index] = flame;
        }
        FlameLeft = flames[0];
        FlameRight = flames[1];

        // Head.
        Neck = Body.Add(new Node3D("neck") { Position = new Vector3(0, 0.78f, 0) });
        Head = Neck.Add(new Node3D("head") { Position = new Vector3(0, 0.5f, 0) });
        var shell = Material3D.Plastic(c.Head);
        if (outfit == MascotOutfit.Manager) shell = shell with { Gloss = 0.9f, Roughness = 0.2f };
        Head.Add(new Node3D("skull", Shapes.RoundedBox(1.26f, 1.04f, 0.92f, 0.3f, 8), shell));
        // The face screen: a flat panel just in front of the head. (A thin box sunk into the head, as bot.html has,
        // drew its hidden sides over the side of the head when the bot turned: painter's sorting has no depth buffer.)
        Head.Add(new Node3D("face", Shapes.Panel(0.98f, 0.7f, 0.18f), new Material3D(0x0B1020, Gloss: 0.5f, Roughness: 0.35f, DepthBias: 0.12f)) { Position = new Vector3(0, 0, 0.47f) });
        foreach (var side in new[] { -1f, 1f })
        {
            Head.Add(new Node3D("ear", Shapes.Capsule(0.1f, 0.16f, 6, 12), plasticLimb) { Rotation = new Vector3(0, 0, MathF.PI / 2), Position = new Vector3(side * 0.66f, 0, 0) });
            Head.Add(new Node3D("cheek", Shapes.Circle(0.07f, 24), Material3D.Flat(0xFF7FB0, 0.6f) with { DepthBias = 0.16f }) { Position = new Vector3(side * 0.32f, -0.15f, 0.485f) });
        }
        Antenna = Head.Add(new Node3D("antenna") { Position = new Vector3(0, 0.52f, 0) });
        Antenna.Add(new Node3D("stalk", Shapes.Cylinder(0.03f, 0.03f, 0.3f, 12), plasticLimb) { Position = new Vector3(0, 0.14f, 0) });
        Antenna.Add(new Node3D("antenna-ball", Shapes.Sphere(0.09f, 24, 16), Material3D.Glow(c.Glow, 1.1f)) { Position = new Vector3(0, 0.33f, 0) });

        // Faces: the persona's own open eyes, and the shared happy, squeezed and surprised ones.
        foreach (var (side, index) in new[] { (-1f, 0), (1f, 1) })
        {
            _eyes[index] = Head.Add(OpenEye(outfit, side, eye));
            _happy[index] = Head.Add(new Node3D("happy", Shapes.Torus(0.08f, 0.025f, 8, 24, MathF.PI), eye) { Position = new Vector3(side * 0.2f, 0.03f, 0.49f), Visible = false });
            var chevron = Head.Add(new Node3D("squeeze") { Position = new Vector3(side * 0.2f, 0.05f, 0.49f), Visible = false });
            foreach (var tilt in new[] { 1f, -1f })
                chevron.Add(new Node3D("stroke", Shapes.Box(0.15f, 0.04f, 0.02f), eye) { Position = new Vector3(0, tilt * 0.04f, 0), Rotation = new Vector3(0, 0, -side * tilt * 0.55f) });
            _squeeze[index] = chevron;
        }
        _smile = Head.Add(new Node3D("smile", Shapes.Torus(0.09f, 0.022f, 8, 24, MathF.PI), eye) { Rotation = new Vector3(0, 0, MathF.PI), Position = new Vector3(0, -0.16f, 0.49f) });
        _mouthO = Head.Add(new Node3D("mouth-o", Shapes.Torus(0.06f, 0.02f, 8, 24), eye) { Position = new Vector3(0, -0.18f, 0.49f), Visible = false });

        // Arms: a capsule upper arm and a ball hand, hanging from the shoulder; the shoulder turns to point.
        Node3D Arm(float side)
        {
            var shoulder = Body.Add(new Node3D(side < 0 ? "arm-left" : "arm-right") { Position = new Vector3(side * 0.5f, 0.58f, 0.05f) });
            shoulder.Add(new Node3D("upper", Shapes.Capsule(0.075f, ArmLength - 0.15f, 6, 12), plasticLimb) { Position = new Vector3(0, -ArmLength / 2 + 0.04f, 0) });
            shoulder.Add(new Node3D("hand", Shapes.Sphere(0.12f, 20, 14), Material3D.Plastic(c.Glow)) { Position = new Vector3(0, -ArmLength, 0) });
            return shoulder;
        }
        ArmLeft = Arm(-1);
        ArmRight = Arm(1);
        Dress(outfit, eye);
        SetThrust(0, 0);
        var triangles = 0;
        Root.Walk(Matrix4x4.Identity, (node, _) => triangles += node.Mesh?.TriangleCount ?? 0);
        Trace.WriteLine($"MascotModel: {outfit} built in {watch.ElapsedMilliseconds} ms, {triangles} triangles, body #{c.Body:X6}");
    }

    /// <summary>One open eye for the outfit, on <paramref name="side"/> (-1 the viewer's left).</summary>
    private static Node3D OpenEye(MascotOutfit outfit, float side, Material3D eye)
    {
        var at = new Vector3(side * 0.2f, 0.05f, 0.49f);
        switch (outfit)
        {
            case MascotOutfit.WebsiteTester when side > 0:
                // Peering: the viewer's right eye squints to a line.
                return new Node3D("eye", Shapes.Box(0.17f, 0.045f, 0.02f), eye) { Position = at + new Vector3(0, -0.01f, 0), Rotation = new Vector3(0, 0, -0.18f) };
            case MascotOutfit.Coder:
            {
                // A prompt for eyes: ">" on the left, a blinking "_" on the right.
                var group = new Node3D("eye") { Position = at };
                if (side < 0)
                {
                    foreach (var tilt in new[] { 1f, -1f })
                        group.Add(new Node3D("prompt", Shapes.Box(0.13f, 0.04f, 0.02f), eye) { Position = new Vector3(0, tilt * 0.035f, 0), Rotation = new Vector3(0, 0, -tilt * 0.6f) });
                }
                else
                {
                    group.Add(new Node3D("cursor", Shapes.Box(0.15f, 0.045f, 0.02f), eye) { Position = new Vector3(0, -0.06f, 0) });
                }
                return group;
            }
            case MascotOutfit.YourOwn:
            {
                // Sparkles: a four-pointed star of crossed bars, a long pair and a short diagonal pair.
                var group = new Node3D("eye") { Position = at };
                group.Add(new Node3D("ray", Shapes.Box(0.04f, 0.2f, 0.02f), eye));
                group.Add(new Node3D("ray", Shapes.Box(0.2f, 0.04f, 0.02f), eye));
                group.Add(new Node3D("ray", Shapes.Box(0.03f, 0.1f, 0.02f), eye) { Rotation = new Vector3(0, 0, MathF.PI / 4) });
                group.Add(new Node3D("ray", Shapes.Box(0.03f, 0.1f, 0.02f), eye) { Rotation = new Vector3(0, 0, -MathF.PI / 4) });
                return group;
            }
            default:
                return new Node3D("eye", Shapes.Capsule(0.06f, 0.1f, 6, 12), eye) { Position = at };
        }
    }

    /// <summary>The persona's clothes and props.</summary>
    private void Dress(MascotOutfit outfit, Material3D eye)
    {
        var c = Colours;
        var trim = Material3D.Plastic(c.Trim);
        var white = Material3D.Matte(0xF3F7FF, 0.5f);
        // Held things go in the hands (children of the shoulders), so they follow the arms when the bot points.
        var leftHand = ArmLeft.Add(new Node3D("left-hand-prop") { Position = new Vector3(0, -ArmLength - 0.05f, 0.12f) });
        var rightHand = ArmRight.Add(new Node3D("right-hand-prop") { Position = new Vector3(0, -ArmLength - 0.05f, 0.12f) });
        switch (outfit)
        {
            case MascotOutfit.Accountant:
            {
                // The website's: waistcoat, white shirt V, bowtie, two glowing buttons, a calculator in the pocket, a monocle.
                Body.Add(new Node3D("waistcoat", Shapes.RoundedBox(0.66f, 0.6f, 0.05f, 0.12f, 4), trim) { Position = new Vector3(0, 0.34f, 0.3f) });
                Body.Add(new Node3D("shirt", Shapes.Triangle(new Vector2(-0.15f, 0), new Vector2(0.15f, 0), new Vector2(0, -0.3f)), Material3D.Matte(Shirt)) { Position = new Vector3(0, 0.64f, 0.33f) });
                var bowtie = Body.Add(new Node3D("bowtie") { Position = new Vector3(0, 0.6f, 0.345f) });
                foreach (var side in new[] { -1f, 1f })
                    bowtie.Add(new Node3D("wing", Shapes.Cone(0.075f, 0.13f, 3), trim) { Rotation = new Vector3(0, 0, side * MathF.PI / 2), Position = new Vector3(side * 0.065f, 0, 0) });
                bowtie.Add(new Node3D("knot", Shapes.Sphere(0.035f, 12, 12), trim));
                foreach (var y in new[] { 0.32f, 0.18f })
                    Body.Add(new Node3D("button", Shapes.Sphere(0.03f, 12, 12), Material3D.Glow(c.Glow, 0.5f)) { Position = new Vector3(0, y, 0.335f) });
                var calculator = Body.Add(new Node3D("calculator") { Position = new Vector3(0.2f, 0.47f, 0.33f), Rotation = new Vector3(0, 0, -0.12f) });
                calculator.Add(new Node3D("calculator-body", Shapes.RoundedBox(0.13f, 0.17f, 0.03f, 0.015f, 2), Material3D.Matte(Shirt, 0.5f)));
                calculator.Add(new Node3D("calculator-screen", Shapes.Box(0.09f, 0.04f, 0.004f), Material3D.Flat(Suit)) { Position = new Vector3(0, 0.045f, 0.016f) });
                var monocle = Material3D.Plastic(0xF3F7FF) with { Roughness = 0.3f, Gloss = 0.8f, DepthBias = 0.2f };
                Head.Add(new Node3D("monocle", Shapes.Torus(0.115f, 0.018f, 10, 32), monocle) { Position = new Vector3(0.2f, 0.04f, 0.5f) });
                Head.Add(new Node3D("chain", Shapes.Cylinder(0.008f, 0.008f, 0.26f, 6), monocle) { Position = new Vector3(0.33f, -0.1f, 0.5f), Rotation = new Vector3(0, 0, 0.35f) });
                break;
            }
            case MascotOutfit.WebsiteTester:
            {
                // A magnifying glass in the right hand: brown handle, white rim, a faint lens (seen from both sides).
                var glass = rightHand.Add(new Node3D("magnifier") { Rotation = new Vector3(0, 0, 0.15f) });
                glass.Add(new Node3D("handle", Shapes.Cylinder(0.035f, 0.04f, 0.26f, 10), Material3D.Plastic(0x5B3B0A)) { Position = new Vector3(0, -0.1f, 0) });
                glass.Add(new Node3D("rim", Shapes.Torus(0.17f, 0.03f, 10, 32), Material3D.Plastic(0xF3F7FF) with { Gloss = 0.9f }) { Position = new Vector3(0, -0.4f, 0) });
                foreach (var flip in new[] { 0f, MathF.PI })
                    glass.Add(new Node3D("lens", Shapes.Circle(0.16f, 28), Material3D.Flat(0xDDF1FF, 0.25f)) { Position = new Vector3(0, -0.4f, 0), Rotation = new Vector3(0, flip, 0) });
                Body.Add(new Node3D("badge", Shapes.RoundedBox(0.2f, 0.12f, 0.03f, 0.03f, 2), Material3D.Glow(c.Glow, 0.4f)) { Position = new Vector3(0.18f, 0.5f, 0.32f) });
                break;
            }
            case MascotOutfit.Researcher:
            {
                // Round glasses, and an open book in the left hand.
                var frames = Material3D.Plastic(0xF3F7FF) with { Gloss = 0.8f, DepthBias = 0.2f };
                foreach (var side in new[] { -1f, 1f })
                    Head.Add(new Node3D("lens-rim", Shapes.Torus(0.13f, 0.022f, 10, 30), frames) { Position = new Vector3(side * 0.2f, 0.05f, 0.5f) });
                Head.Add(new Node3D("bridge", Shapes.Cylinder(0.015f, 0.015f, 0.14f, 6), frames) { Position = new Vector3(0, 0.08f, 0.5f), Rotation = new Vector3(0, 0, MathF.PI / 2) });
                var book = leftHand.Add(new Node3D("book") { Position = new Vector3(0, -0.12f, 0.05f), Rotation = new Vector3(-0.3f, 0, 0) });
                book.Add(new Node3D("cover", Shapes.RoundedBox(0.5f, 0.34f, 0.03f, 0.01f, 2), trim) { Position = new Vector3(0, 0, -0.03f) });
                foreach (var side in new[] { -1f, 1f })
                {
                    var page = book.Add(new Node3D("page", Shapes.Box(0.22f, 0.3f, 0.025f), white) { Position = new Vector3(side * 0.12f, 0, 0), Rotation = new Vector3(0, side * -0.28f, 0) });
                    foreach (var y in new[] { 0.08f, 0.02f, -0.04f })
                        page.Add(new Node3D("line", Shapes.Box(0.14f, 0.018f, 0.004f), Material3D.Flat(c.Body)) { Position = new Vector3(0, y, 0.014f) });
                }
                break;
            }
            case MascotOutfit.AdminHelper:
            {
                // A headset over the head with a mic by the mouth, and a clipboard with a tick in the left hand.
                var band = Material3D.Plastic(c.Trim);
                Head.Add(new Node3D("headband", Shapes.Torus(0.7f, 0.035f, 8, 40, MathF.PI), band) { Position = new Vector3(0, 0.02f, 0) });
                var boomFrom = new Vector3(-0.68f, -0.05f, 0.12f);
                var boomTo = new Vector3(-0.22f, -0.22f, 0.52f);
                var boom = boomTo - boomFrom;
                Head.Add(new Node3D("mic-boom", Shapes.Cylinder(0.018f, 0.018f, boom.Length(), 6), band) { Position = (boomFrom + boomTo) / 2, Orientation = Node3D.Between(Vector3.UnitY, Vector3.Normalize(boom)) });
                Head.Add(new Node3D("mic", Shapes.Sphere(0.045f, 12, 10), band) { Position = boomTo });
                var clipboard = leftHand.Add(new Node3D("clipboard") { Position = new Vector3(0, -0.14f, 0.03f), Rotation = new Vector3(-0.2f, 0, 0.1f) });
                clipboard.Add(new Node3D("board", Shapes.RoundedBox(0.28f, 0.36f, 0.025f, 0.03f, 2), white));
                clipboard.Add(new Node3D("clip", Shapes.RoundedBox(0.12f, 0.06f, 0.04f, 0.015f, 2), band) { Position = new Vector3(0, 0.18f, 0.01f) });
                var tick = Material3D.Glow(c.Body, 0.6f);
                clipboard.Add(new Node3D("tick-short", Shapes.Box(0.08f, 0.035f, 0.01f), tick) { Position = new Vector3(-0.045f, -0.005f, 0.018f), Rotation = new Vector3(0, 0, -0.8f) });
                clipboard.Add(new Node3D("tick-long", Shapes.Box(0.15f, 0.035f, 0.01f), tick) { Position = new Vector3(0.03f, 0.03f, 0.018f), Rotation = new Vector3(0, 0, 0.9f) });
                break;
            }
            case MascotOutfit.Coder:
            {
                // A "</>" badge on the chest, glowing.
                var badge = Body.Add(new Node3D("badge") { Position = new Vector3(0, 0.38f, 0.32f) });
                badge.Add(new Node3D("badge-plate", Shapes.RoundedBox(0.44f, 0.24f, 0.03f, 0.06f, 3), trim));
                var glyph = Material3D.Glow(c.Glow, 0.9f);
                foreach (var (x, side) in new[] { (-0.13f, -1f), (0.13f, 1f) })
                    foreach (var tilt in new[] { 1f, -1f })
                        badge.Add(new Node3D("angle", Shapes.Box(0.08f, 0.025f, 0.01f), glyph) { Position = new Vector3(x, tilt * 0.028f, 0.02f), Rotation = new Vector3(0, 0, -side * tilt * 0.75f) });
                badge.Add(new Node3D("slash", Shapes.Box(0.025f, 0.15f, 0.01f), glyph) { Position = new Vector3(0, 0, 0.02f), Rotation = new Vector3(0, 0, -0.35f) });
                break;
            }
            case MascotOutfit.Manager:
            {
                Antenna.Visible = false;
                var hat = Material3D.Plastic(c.Trim) with { Gloss = 0.85f, Roughness = 0.25f };
                Head.Add(new Node3D("hat-brim", Shapes.Cylinder(0.48f, 0.48f, 0.065f, 32), hat) { Position = new Vector3(0, 0.48f, 0) });
                Head.Add(new Node3D("hat-crown", Shapes.Cylinder(0.31f, 0.34f, 0.31f, 32), hat) { Position = new Vector3(0, 0.65f, 0) });
                Head.Add(new Node3D("hat-band", Shapes.Cylinder(0.34f, 0.35f, 0.055f, 32), Material3D.Plastic(c.Glow)) { Position = new Vector3(0, 0.53f, 0) });
                break;
            }
            default:
            {
                // A made-up persona: a "+" badge (make one yourself).
                var badge = Body.Add(new Node3D("badge") { Position = new Vector3(0.18f, 0.45f, 0.32f) });
                badge.Add(new Node3D("badge-disc", Shapes.Cylinder(0.11f, 0.11f, 0.03f, 24), white) { Rotation = new Vector3(MathF.PI / 2, 0, 0) });
                var plus = Material3D.Glow(c.Body, 0.5f);
                badge.Add(new Node3D("plus", Shapes.Box(0.12f, 0.035f, 0.01f), plus) { Position = new Vector3(0, 0, 0.02f) });
                badge.Add(new Node3D("plus", Shapes.Box(0.035f, 0.12f, 0.01f), plus) { Position = new Vector3(0, 0, 0.02f) });
                break;
            }
        }
    }

    /// <summary>Shows one face.</summary>
    public void SetFace(MascotFace face)
    {
        for (var i = 0; i < 2; i++)
        {
            _eyes[i].Visible = face is MascotFace.Open or MascotFace.Surprised;
            _eyes[i].Scale = face == MascotFace.Surprised ? new Vector3(1.25f, 1.3f, 1) : Vector3.One;
            _happy[i].Visible = face == MascotFace.Happy;
            _squeeze[i].Visible = face == MascotFace.Squeeze;
        }
        _smile.Visible = face is MascotFace.Open or MascotFace.Happy;
        _mouthO.Visible = face is MascotFace.Surprised or MascotFace.Squeeze;
    }

    /// <summary>Shows the mouth open (talking) or closed, with the current face.</summary>
    public void SetMouthOpen(bool open)
    {
        if (!_smile.Visible && !_mouthO.Visible) return;
        _mouthO.Visible = open;
        _smile.Visible = !open;
    }

    /// <summary>
    /// Sizes the flames for <paramref name="thrust"/> (0 = off, 1 = hovering, 2 = full burn), flickering with
    /// <paramref name="time"/> in seconds.
    /// </summary>
    public void SetThrust(float thrust, float time)
    {
        var on = thrust > 0.02f;
        FlameLeft.Visible = FlameRight.Visible = on;
        if (!on) return;
        var length = 0.7f + 0.5f * thrust;
        FlameLeft.Scale = new Vector3(1 + 0.08f * MathF.Sin(time * 47), length * (1 + 0.16f * MathF.Sin(time * 31)), 1 + 0.08f * MathF.Sin(time * 41));
        FlameRight.Scale = new Vector3(1 + 0.08f * MathF.Sin(time * 43 + 1), length * (1 + 0.16f * MathF.Sin(time * 37 + 2)), 1 + 0.08f * MathF.Sin(time * 39 + 1));
    }

    /// <summary>
    /// Points an arm's hand along <paramref name="direction"/>, given in the body's space (+Y up, +Z forward, +X to the
    /// viewer's right when it faces you). A zero direction lets it hang.
    /// </summary>
    public static void PointArm(Node3D arm, Vector3 direction)
    {
        ArgumentNullException.ThrowIfNull(arm);
        // The arm hangs along -Y from its shoulder.
        arm.Orientation = direction.LengthSquared() < 1e-6f ? null : Node3D.Between(-Vector3.UnitY, direction);
    }
}
