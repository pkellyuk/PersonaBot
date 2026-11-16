using System.Numerics;
using PersonaBot.Mascot;
using SkiaSharp;
using Xunit;

/// <summary>The 3D mascot: its shapes, its posing, and that it draws (frames are written for eyeballing when PERSONABOT_MASCOT_FRAMES names a folder).</summary>
public sealed class MascotTests
{
    [Fact]
    public void ShapesAreClosedAndTheirNormalsPointOut()
    {
        foreach (var (name, mesh) in new[]
        {
            ("rounded box", Shapes.RoundedBox(1.26f, 1.04f, 0.92f, 0.3f, 8)),
            ("sphere", Shapes.Sphere(0.5f)),
            ("capsule", Shapes.Capsule(0.1f, 0.2f)),
            ("cylinder", Shapes.Cylinder(0.1f, 0.2f, 0.4f)),
            ("box", Shapes.Box(1, 2, 3))
        })
        {
            Assert.True(mesh.TriangleCount > 0, name);
            for (var i = 0; i < mesh.Positions.Length; i++)
            {
                // From the centre, every normal points the same way as its position (convex shapes).
                if (mesh.Positions[i].LengthSquared() < 1e-6f) continue;
                Assert.True(Vector3.Dot(mesh.Positions[i], mesh.Normals[i]) > -1e-3f, $"{name}: normal {i} points in");
                Assert.InRange(mesh.Normals[i].Length(), 0.99f, 1.01f);
            }
        }
        // The rounded box keeps its size.
        var box = Shapes.RoundedBox(1.26f, 1.04f, 0.92f, 0.3f, 8);
        Assert.InRange(box.Positions.Max(p => p.X), 0.629f, 0.631f);
        Assert.InRange(box.Positions.Max(p => p.Y), 0.519f, 0.521f);
        Assert.InRange(box.Positions.Max(p => p.Z), 0.459f, 0.461f);
        // And on the negative sides too: each of its six faces is where it belongs (the -X, -Y and -Z faces once sat on
        // the opposite sides, leaving the bot's left, bottom and back open).
        Assert.InRange(box.Positions.Min(p => p.X), -0.631f, -0.629f);
        Assert.InRange(box.Positions.Min(p => p.Y), -0.521f, -0.519f);
        Assert.InRange(box.Positions.Min(p => p.Z), -0.461f, -0.459f);
        for (var t = 0; t < box.Indices.Length; t += 3)
        {
            // Every triangle lies on the side its normals face: no face is folded inside out onto the far side.
            var centre = (box.Positions[box.Indices[t]] + box.Positions[box.Indices[t + 1]] + box.Positions[box.Indices[t + 2]]) / 3;
            var normal = box.Normals[box.Indices[t]] + box.Normals[box.Indices[t + 1]] + box.Normals[box.Indices[t + 2]];
            Assert.True(Vector3.Dot(centre, normal) > 0, $"triangle {t / 3} at {centre} faces inward ({normal})");
        }
    }

    [Theory]
    [InlineData(0, 0, 1)]
    [InlineData(1, 0, 0)]
    [InlineData(-1, 0.5f, 0.5f)]
    [InlineData(0, 1, 0)]
    public void AnArmPointsWhereItIsTold(float x, float y, float z)
    {
        var model = new MascotModel();
        var direction = Vector3.Normalize(new Vector3(x, y, z));
        MascotModel.PointArm(model.ArmRight, direction);
        var hand = Vector3.Transform(new Vector3(0, -MascotModel.ArmLength, 0), model.ArmRight.Local) - model.ArmRight.Position;
        Assert.True(Vector3.Distance(Vector3.Normalize(hand), direction) < 1e-3f, $"hand points {hand}");
    }

    [Fact]
    public void TheBotDrawsWithItsGlowAndItsFaces()
    {
        var model = new MascotModel();
        var renderer = new Renderer3D();
        var folder = Environment.GetEnvironmentVariable("PERSONABOT_MASCOT_FRAMES");
        foreach (var (name, pose) in Poses(model))
        {
            pose();
            using var surface = SKSurface.Create(new SKImageInfo(400, 400, SKColorType.Bgra8888, SKAlphaType.Premul));
            surface.Canvas.Clear(new SKColor(0x05, 0x07, 0x0F));
            var drawn = renderer.Render(surface.Canvas, 400, 400, model.Root, Matrix4x4.CreateRotationY(0.35f));
            Assert.True(drawn > 1000, $"{name}: only {drawn} triangles drawn");
            using var image = surface.Snapshot();
            using var pixels = image.PeekPixels();
            if (folder != null)
            {
                Directory.CreateDirectory(folder);
                using var data = image.Encode(SKEncodedImageFormat.Png, 90);
                File.WriteAllBytes(Path.Combine(folder, $"mascot-{name}.png"), data.ToArray());
            }
            // The bot fills a good part of the frame.
            var covered = 0;
            for (var y = 0; y < 400; y += 4)
                for (var x = 0; x < 400; x += 4)
                    if (pixels.GetPixelColor(x, y) != new SKColor(0x05, 0x07, 0x0F)) covered++;
            Assert.True(covered > 400, $"{name}: only {covered} of 10000 samples show the bot");
        }
    }

    [Fact]
    public void EveryPersonaHasItsOwnLook()
    {
        var renderer = new Renderer3D();
        var folder = Environment.GetEnvironmentVariable("PERSONABOT_MASCOT_FRAMES");
        var bodies = new HashSet<uint>();
        // A sheet of every outfit, three-quarter view, the right arm out (for the props in hand).
        const int Cell = 320;
        var outfits = Enum.GetValues<MascotOutfit>();
        using var sheet = SKSurface.Create(new SKImageInfo(Cell * outfits.Length, Cell, SKColorType.Bgra8888, SKAlphaType.Premul));
        sheet.Canvas.Clear(new SKColor(0x10, 0x16, 0x28));
        for (var i = 0; i < outfits.Length; i++)
        {
            var model = new MascotModel(outfits[i]);
            Assert.Equal(outfits[i], model.Outfit);
            Assert.True(bodies.Add(model.Colours.Body), $"{outfits[i]} shares a body colour");
            model.SetThrust(1, 0.4f);
            MascotModel.PointArm(model.ArmRight, new Vector3(0.9f, 0.25f, 0.5f));
            sheet.Canvas.Save();
            sheet.Canvas.Translate(i * Cell, 0);
            var drawn = renderer.Render(sheet.Canvas, Cell, Cell, model.Root, Matrix4x4.CreateRotationY(0.4f));
            sheet.Canvas.Restore();
            Assert.True(drawn > 1000, $"{outfits[i]}: only {drawn} triangles");
        }
        if (folder == null) return;
        Directory.CreateDirectory(folder);
        using var image = sheet.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Png, 90);
        File.WriteAllBytes(Path.Combine(folder, "mascot-personas.png"), data.ToArray());
    }

    [Fact]
    public void TurnedEitherWayTheHeadIsWhole()
    {
        // 16 Nov 2026: turned to its left, the side of the head showed the face screen's dark hidden sides (a box sunk
        // into the head, sorted in front of the skull). The screen is now a flat panel; this renders the turns for a look,
        // and checks the side of the head shows the head's colour, not the screen's near-black.
        var renderer = new Renderer3D();
        var yaws = new[] { -1.1f, -0.6f, 0f, 0.6f, 1.1f };
        const int Cell = 300;
        using var sheet = SKSurface.Create(new SKImageInfo(Cell * yaws.Length, Cell, SKColorType.Bgra8888, SKAlphaType.Premul));
        sheet.Canvas.Clear(new SKColor(0x10, 0x16, 0x28));
        var model = new MascotModel(MascotOutfit.WebsiteTester);
        model.SetThrust(1, 0.3f);
        for (var i = 0; i < yaws.Length; i++)
        {
            sheet.Canvas.Save();
            sheet.Canvas.Translate(i * Cell, 0);
            renderer.Render(sheet.Canvas, Cell, Cell, model.Root, Matrix4x4.CreateRotationY(yaws[i]));
            sheet.Canvas.Restore();
        }
        using var image = sheet.Snapshot();
        if (Environment.GetEnvironmentVariable("PERSONABOT_MASCOT_FRAMES") is { } folder)
        {
            Directory.CreateDirectory(folder);
            using var data = image.Encode(SKEncodedImageFormat.Png, 90);
            File.WriteAllBytes(Path.Combine(folder, "mascot-turned.png"), data.ToArray());
        }
        // In the strongest turns, a row through the middle of the head, from the head's edge on the side it turned
        // towards, inward: the first bot-coloured pixels are the head's own colour (bright), not the screen's.
        using var pixels = image.PeekPixels();
        foreach (var (index, fromRight) in new[] { (0, false), (4, true) })
        {
            var y = (int)(Cell * 0.28f);
            var x0 = index * Cell;
            var xs = fromRight ? Enumerable.Range(0, Cell).Select(x => x0 + Cell - 1 - x) : Enumerable.Range(0, Cell).Select(x => x0 + x);
            var background = new SKColor(0x10, 0x16, 0x28);
            var first = xs.Select(x => pixels.GetPixelColor(x, y)).Where(c => c != background).Take(6).ToList();
            Assert.True(first.Count == 6, $"turn {yaws[index]}: no head found on row {y}");
            var brightness = first.Average(c => (c.Red + c.Green + c.Blue) / 3.0);
            Assert.True(brightness > 60, $"turn {yaws[index]}: the side of the head is dark ({brightness:0}), as if the face screen covers it");
        }
    }

    [Theory]
    [InlineData("accountant", MascotOutfit.Accountant)]
    [InlineData("website-tester", MascotOutfit.WebsiteTester)]
    [InlineData("coder", MascotOutfit.Coder)]
    [InlineData("robot-7", MascotOutfit.YourOwn)]
    [InlineData(null, MascotOutfit.YourOwn)]
    public void APersonasAvatarPicksItsOutfit(string? avatar, MascotOutfit expected) => Assert.Equal(expected, MascotModel.OutfitFor(avatar));

    [Fact]
    public void AMadeUpPersonaWearsItsOwnColour()
    {
        Assert.Equal(0xF472B6u, MascotModel.ParseColour("#F472B6"));
        Assert.Null(MascotModel.ParseColour("pink"));
        var own = new MascotModel(MascotOutfit.YourOwn, 0x336699);
        Assert.Equal(0x336699u, own.Colours.Body);
        // A brand persona keeps its brand colour whatever it's given.
        Assert.Equal(MascotModel.Teal, new MascotModel(MascotOutfit.Accountant, 0x336699).Colours.Body);
        // Shading matches make_brand.py: darker multiplies, lighter mixes towards white.
        Assert.Equal(0x7F7F7Fu, MascotModel.Shade(0xFFFFFF, -0.5f));
        Assert.Equal(0x7F7F7Fu, MascotModel.Shade(0x000000, 0.5f));
    }

    [Fact]
    public void EveryMoveFinishesAndEndsWhereItShould()
    {
        var actor = new MascotActor("test", new MascotModel(), new Vector2(1500, 400)) { Area = new Vector2(1400, 900) };
        var fly = actor.FlyTo(new Vector2(700, 300));
        var say = actor.Say("Hello there");
        var point = actor.PointAt(new Vector2(300, 500), 1, "This button does a thing.");
        var tap = actor.Tap(new Vector2(300, 500));
        var dance = actor.DanceOn(new Vector2(600, 600), 1);
        var fall = actor.FallOff(new Vector2(600, 600), 680);
        var celebrate = actor.Celebrate();
        var sawSpeech = false;
        var sawTap = false;
        var sawStanding = false;
        for (var frame = 0; frame < 60 * 60 && actor.Busy; frame++)
        {
            actor.Update(1 / 60f);
            sawSpeech |= actor.Speech != null;
            sawTap |= actor.LastTap != null;
            sawStanding |= actor.Standing;
            Assert.True(float.IsFinite(actor.Position.X) && float.IsFinite(actor.Position.Y), $"frame {frame}: {actor.Position}");
        }
        Assert.False(actor.Busy, "still busy after a minute");
        foreach (var task in new[] { fly, say, point, tap, dance, fall, celebrate }) Assert.True(task.IsCompleted);
        Assert.True(sawSpeech && sawTap && sawStanding);
        Assert.Null(actor.Speech);
        Assert.Equal(new Vector2(300, 500), actor.LastTap!.Value.At);
    }

    [Fact]
    public void AFreeBotHoversWhereItsToldPointsAndTalks()
    {
        var actor = new MascotActor("test", new MascotModel(MascotOutfit.Coder), new Vector2(100, 100)) { Area = new Vector2(1400, 900) };
        actor.Goal = new Vector2(600, 400);
        actor.PointTarget = new Vector2(900, 400);
        actor.SayNow("This button starts the machine.");
        for (var frame = 0; frame < 60 * 4; frame++) actor.Update(1 / 60f);
        Assert.True(Vector2.Distance(actor.Position, new Vector2(600, 400)) < 5, $"at {actor.Position}");
        Assert.Equal("This button starts the machine.", actor.Speech);
        // Turned towards what it points at (to its right), and the right arm raised towards it.
        Assert.True(actor.Yaw > 0.3f, $"yaw {actor.Yaw}");
        Assert.NotNull(actor.Model.ArmRight.Orientation);
        // The same words don't restart the bubble; null clears it; a queued step takes over from free mode.
        var started = actor.SpeechStarted;
        actor.SayNow("This button starts the machine.");
        Assert.Equal(started, actor.SpeechStarted);
        actor.SayNow(null);
        Assert.Null(actor.Speech);
        var fly = actor.FlyTo(new Vector2(200, 200));
        actor.Update(1 / 60f);
        actor.SayNow("ignored while busy");
        Assert.Null(actor.Speech);
        for (var frame = 0; frame < 60 * 4 && !fly.IsCompleted; frame++) actor.Update(1 / 60f);
        Assert.True(fly.IsCompleted);
    }

    [Fact]
    public void AFreeBotFacesThePointerUnlessItsPointing()
    {
        var actor = new MascotActor("test", new MascotModel(), new Vector2(600, 400)) { Goal = new Vector2(600, 400) };
        void Settle() { for (var frame = 0; frame < 90; frame++) actor.Update(1 / 60f); }
        actor.LookAt = new Vector2(900, 400);
        Settle();
        Assert.True(actor.Yaw > 0.3f, $"pointer to the right, yaw {actor.Yaw}");
        actor.LookAt = new Vector2(300, 150);
        Settle();
        Assert.True(actor.Yaw < -0.3f, $"pointer to the left, yaw {actor.Yaw}");
        // Above it: the head tips back (a negative pitch about X lifts the face).
        Assert.True(actor.Model.Neck.Rotation.X < -0.05f, $"pointer above, neck {actor.Model.Neck.Rotation.X}");
        // Pointing something out wins: the pointer is left, the thing it's explaining is right.
        actor.PointTarget = new Vector2(1000, 400);
        Settle();
        Assert.True(actor.Yaw > 0.3f, $"pointing right, yaw {actor.Yaw}");
    }

    [Fact]
    public void BotControlHasThreeModesInOrder()
    {
        Assert.Equal(new[] { "Helpful", "Quiet", "Off" }, HelperBotMode.All);
        Assert.Equal("Quiet", HelperBotMode.Next("Helpful"));
        Assert.Equal("Off", HelperBotMode.Next("Quiet"));
        Assert.Equal("Helpful", HelperBotMode.Next("Off"));
        Assert.Equal("Quiet", HelperBotMode.Normalize(" quiet "));
        Assert.Equal("Helpful", HelperBotMode.Normalize(null));
        Assert.Equal("Helpful", HelperBotMode.Normalize("loud"));
    }

    [Fact]
    public void TheFirstOnOffSettingBecomesBotControl()
    {
        // Settings saved by the 16 Nov builds had "MascotCompanion": false for a bot switched off.
        var off = System.Text.Json.JsonSerializer.Deserialize<PersonaBot.Settings>("""{ "MascotCompanion": false }""")!;
        Assert.Equal("Off", off.HelperBot);
        var on = System.Text.Json.JsonSerializer.Deserialize<PersonaBot.Settings>("""{ "MascotCompanion": true }""")!;
        Assert.Equal("Helpful", on.HelperBot);
        Assert.Equal("Helpful", new PersonaBot.Settings().HelperBot);
        // Written back, only the new setting remains.
        var json = System.Text.Json.JsonSerializer.Serialize(off);
        Assert.DoesNotContain("MascotCompanion", json);
        Assert.Contains("\"HelperBot\":\"Off\"", json);
    }

    [Theory]
    // 16 Nov 2026: a wide but short control (top 204, bottom 221.6) gave a range of 224..201.6, and Math.Clamp threw.
    [InlineData(300f, 224f, 201.6f, 212.8f)]
    [InlineData(150f, 100f, 200f, 150f)]
    [InlineData(50f, 100f, 200f, 100f)]
    [InlineData(250f, 100f, 200f, 200f)]
    public void PointingAtAThinControlNeverThrows(float value, float low, float high, float expected) =>
        Assert.Equal(expected, MascotCompanion.Within(value, low, high), 3);

    [Fact]
    public void AThrownBotTumblesThenSettles()
    {
        var actor = new MascotActor("test", new MascotModel(), new Vector2(500, 300));
        actor.Grab();
        actor.Carry(new Vector2(520, 320));
        Assert.Equal(new Vector2(520, 320), actor.Position);
        actor.Release(new Vector2(900, -200));
        Assert.True(actor.Tumbling && actor.Loose);
        for (var frame = 0; frame < 60 * 5; frame++) actor.Update(1 / 60f);
        Assert.False(actor.Tumbling);
        Assert.True(actor.Velocity.Length() < 5, $"still moving at {actor.Velocity}");
        Assert.InRange(MathF.Abs(actor.Bank), 0, 0.5f);
    }

    private static IEnumerable<(string, Action)> Poses(MascotModel model)
    {
        yield return ("idle", () => { model.SetFace(MascotFace.Open); model.SetThrust(0, 0); });
        yield return ("flying", () =>
        {
            model.SetFace(MascotFace.Happy);
            model.SetThrust(1.4f, 0.3f);
            model.Body.Rotation = new Vector3(0.3f, 0, 0);
            model.HipLeft.Rotation = new Vector3(-0.35f, 0, 0);
            model.HipRight.Rotation = new Vector3(-0.2f, 0, 0);
        });
        yield return ("pointing", () =>
        {
            model.SetFace(MascotFace.Open);
            model.SetThrust(1, 0.7f);
            model.Body.Rotation = Vector3.Zero;
            MascotModel.PointArm(model.ArmRight, new Vector3(1, 0.35f, 0.4f));
        });
        yield return ("surprised", () =>
        {
            model.SetFace(MascotFace.Surprised);
            MascotModel.PointArm(model.ArmLeft, new Vector3(-0.8f, 1, 0));
            MascotModel.PointArm(model.ArmRight, new Vector3(0.8f, 1, 0));
        });
    }
}
