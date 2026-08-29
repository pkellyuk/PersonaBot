using Automaton.Core.Services;
using Automaton.WindowsDirector.Rendering;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace Automaton.WindowsDirector;

/// <summary>Short-lived, camera-facing scene captions emitted by the vision model.</summary>
public sealed partial class DirectorGame
{
    private const double SceneCaptionLifetimeMs = 4_800;
    private const int MaximumSceneCaptions = 3;

    private readonly List<SceneCaption> _sceneCaptions = [];

    private sealed record SceneCaption(string Text, double BornAtMs);

    private void AddSceneCaption(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        _sceneCaptions.Add(new SceneCaption(text.Trim(), _elapsedMs));

        if (_sceneCaptions.Count > MaximumSceneCaptions)
        {
            _sceneCaptions.RemoveRange(0, _sceneCaptions.Count - MaximumSceneCaptions);
        }

        AutomatonDebug.Log($"DirectorGame: scene caption '{text}' added");
    }

    private void DrawSceneCaptions(TextRenderer renderer, Viewport viewport, SpatialSceneRenderer scene)
    {
        for (var index = _sceneCaptions.Count - 1; index >= 0; index--)
        {
            var caption = _sceneCaptions[index];
            var age = _elapsedMs - caption.BornAtMs;
            if (age >= SceneCaptionLifetimeMs)
            {
                _sceneCaptions.RemoveAt(index);
                continue;
            }

            var progress = Math.Clamp((float)(age / SceneCaptionLifetimeMs), 0f, 1f);
            var dissolve = progress <= 0.58f
                ? 1f
                : 1f - MathHelper.SmoothStep(0f, 1f, (progress - 0.58f) / 0.42f);
            var rise = progress * 72f;

            // The 3D head anchor is projected to the 2D overlay, so captions follow
            // TAL in the room but are always front-facing to the camera.
            var screenPoint = scene.ProjectAvatarCaption(viewport);
            if (screenPoint.X < -160 || screenPoint.X > viewport.Width + 160 ||
                screenPoint.Y < -50 || screenPoint.Y > viewport.Height + 80)
            {
                continue;
            }

            var lines = renderer.Wrap(renderer.Heading, caption.Text, Math.Min(380f, viewport.Width * 0.45f));
            var startY = screenPoint.Y - 14f - rise - lines.Count * renderer.Heading.LineHeight;
            var colour = Theme.WithAlpha(Color.Lerp(Theme.Cyan, Theme.Director, progress), dissolve);
            for (var lineIndex = 0; lineIndex < lines.Count; lineIndex++)
            {
                renderer.DrawTextCentred(
                    renderer.Heading,
                    lines[lineIndex],
                    screenPoint.X,
                    startY + lineIndex * renderer.Heading.LineHeight,
                    colour);
            }
        }
    }
}
