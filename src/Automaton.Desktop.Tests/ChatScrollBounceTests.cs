using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Automaton.UI.Controls;
using Automaton.UI.Converters;
using Automaton.UI.Services;
using Xunit;
using Xunit.Abstractions;

namespace Automaton.Desktop.Tests;

/// <summary>
/// Scroll regressions: a long chat (over the virtualizing threshold) followed and wheeled through,
/// and a long Inbox Alert whose Close button must stay reachable.
/// </summary>
[Collection(AvaloniaHeadlessCollection.Name)]
public sealed class ChatScrollBounceTests
{
    private readonly ITestOutputHelper _output;

    public ChatScrollBounceTests(ITestOutputHelper output)
    {
        _output = output;
    }

    /// <summary>
    /// The bounce in the syslog (8 Nov 2026): a long chat whose bubbles range from one line to
    /// tens of thousands of pixels, followed at the bottom while a turn adds and grows messages.
    /// The virtual panel's guessed height swung by tens of thousands of pixels, and every
    /// ScrollToEnd landed on the guess, showing messages from the middle. Following must keep
    /// the newest message on screen on every frame, not only once things settle.
    /// </summary>
    [Fact]
    public Task FollowingALongChatOfWildlyMixedHeightsKeepsTheNewestMessageOnScreen() => Run(() =>
    {
        var random = new Random(8);
        double NextHeight() => random.NextDouble() switch
        {
            < 0.05 => 8000 + random.Next(20000),
            < 0.30 => 300 + random.Next(900),
            _ => 40 + random.Next(80)
        };

        var heights = new List<double>(Enumerable.Range(0, 470).Select(_ => NextHeight()));
        var grownLate = new HashSet<int>();
        var source = new System.Collections.ObjectModel.ObservableCollection<int>(Enumerable.Range(0, heights.Count));
        var items = new ItemsControl
        {
            ItemsSource = source,
            ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel()),
            ItemTemplate = new FuncDataTemplate<int>((index, _) =>
            {
                // A fifth of the bubbles get their real height a moment after they first
                // appear, as a screenshot that decodes late or a block that expands does.
                if (index % 5 != 2 || !grownLate.Add(index))
                {
                    return new Border { Height = heights[index] };
                }

                var border = new Border { Height = 40 };
                Dispatcher.UIThread.Post(() => border.Height = heights[index], DispatcherPriority.Background);
                return border;
            })
        };
        var scroller = new ScrollViewer { Content = items, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        var window = new Window { Width = 700, Height = 760, Content = scroller };
        using var scroll = new TranscriptScrollController(scroller, (_, _, _, _, _) => { });
        source.CollectionChanged += (_, _) => scroll.RequestFollow();
        window.Show();
        scroll.Follow();
        Pump();

        var misses = 0;
        var extents = new List<double>();
        for (var step = 0; step < 60; step++)
        {
            heights.Add(NextHeight());
            source.Add(heights.Count - 1);

            // One frame at a time: what the reader sees between passes is the bounce.
            for (var frame = 0; frame < 6; frame++)
            {
                Dispatcher.UIThread.RunJobs();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                extents.Add(scroller.Extent.Height);
                // The newest message, or the one before it on the frame it arrives, is on screen.
                var visible = OnScreen(items, scroller, source.Count - 1) || OnScreen(items, scroller, source.Count - 2);
                if (!visible)
                {
                    misses++;
                    _output.WriteLine($"step {step} frame {frame}: newest message not on screen; offset {scroller.Offset.Y:F0}, extent {scroller.Extent.Height:F0}");
                }
            }
        }

        _output.WriteLine($"misses {misses}; extent ranged {extents.Min():F0}..{extents.Max():F0}");
        Assert.Equal(0, misses);
        window.Close();
    });

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task WheelingDownALongChatNeverMovesItUp(bool markdown, bool growing) => Run(() =>
    {
        const int count = 470;
        var heights = Enumerable.Range(0, count).Select(i => i % 7 == 0 ? 2400.0 : i % 3 == 0 ? 600.0 : 50.0).ToArray();
        var source = new System.Collections.ObjectModel.ObservableCollection<int>(Enumerable.Range(0, count));
        var tail = "Working";
        MarkdownText? last = null;
        var items = new ItemsControl
        {
            ItemsSource = source,
            ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel()),
            ItemTemplate = new FuncDataTemplate<int>((index, _) =>
            {
                if (!markdown)
                {
                    return new Border { Height = heights[index] };
                }

                var lines = index % 7 == 0 ? 120 : index % 3 == 0 ? 25 : 1;
                var text = index == count - 1
                    ? tail
                    : $"## Message {index}\n\n" + string.Join("\n\n", Enumerable.Repeat("A paragraph with several lines of text that wraps across the available viewport width, like a real reply does.", lines));
                var block = new MarkdownText { FontSize = 15, Text = text };
                if (index == count - 1)
                {
                    last = block;
                }

                return block;
            })
        };
        var scroller = new ScrollViewer { Content = items, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        var window = new Window { Width = 700, Height = 600, Content = scroller };
        using var scroll = new TranscriptScrollController(scroller, (_, _, _, _, _) => { });
        window.Show();
        scroll.Follow();
        Pump();

        // Read from part way up, then wheel down towards the end.
        scroll.Restore(false, scroller.Extent.Height * 0.6);
        Pump();
        var previous = scroller.Offset.Y;
        var bounces = 0;
        for (var notch = 0; notch < 4000 && scroller.Offset.Y < scroller.Extent.Height - scroller.Viewport.Height - 1; notch++)
        {
            window.MouseWheel(new Point(350, 300), new Vector(0, -5));
            if (growing && last != null && notch % 5 == 0)
            {
                tail += " more streamed words arrive here";
                last.Text = tail;
                scroll.RequestFollow();
            }

            Pump();
            var now = scroller.Offset.Y;
            if (now < previous - 1)
            {
                bounces++;
                _output.WriteLine($"notch {notch}: offset {previous:F0} -> {now:F0} (extent {scroller.Extent.Height:F0})");
            }

            previous = now;
        }

        _output.WriteLine($"end offset {scroller.Offset.Y:F0}, extent {scroller.Extent.Height:F0}, viewport {scroller.Viewport.Height:F0}, bounces {bounces}");
        Assert.Equal(0, bounces);
        window.Close();
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task WheelingDownPastAFocusedBubbleNeverMovesItUp(bool virtualized) => Run(() =>
    {
        var count = virtualized ? 470 : 120;
        var items = new ItemsControl
        {
            ItemsSource = Enumerable.Range(0, count).ToArray(),
            ItemsPanel = virtualized ? new FuncTemplate<Panel?>(() => new VirtualizingStackPanel()) : new FuncTemplate<Panel?>(() => new StackPanel()),
            ItemTemplate = new FuncDataTemplate<int>((index, _) => new SelectableTextBlock
            {
                Name = $"bubble{index}",
                TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                Text = $"Message {index}\n" + string.Join("\n", Enumerable.Repeat("A line of a reply that the reader may click on to select.", 1 + (index * 7 % 13)))
            })
        };
        var scroller = new ScrollViewer { Content = items, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        var window = new Window { Width = 700, Height = 600, Content = scroller };
        using var scroll = new TranscriptScrollController(scroller, (_, _, _, _, _) => { });
        window.Show();
        scroll.Follow();
        Pump();
        scroll.Restore(false, scroller.Extent.Height * 0.5);
        Pump();

        // Click a bubble in view, as when selecting text in it.
        window.MouseDown(new Point(300, 100), MouseButton.Left);
        window.MouseUp(new Point(300, 100), MouseButton.Left);
        Pump();
        _output.WriteLine($"focused: {(TopLevel.GetTopLevel(scroller)?.FocusManager?.GetFocusedElement() as Control)?.Name}");

        var previous = scroller.Offset.Y;
        var bounces = 0;
        for (var notch = 0; notch < 300 && scroller.Offset.Y < scroller.Extent.Height - scroller.Viewport.Height - 1; notch++)
        {
            window.MouseWheel(new Point(350, 300), new Vector(0, -3));
            Pump();
            var now = scroller.Offset.Y;
            if (now < previous - 1)
            {
                bounces++;
                _output.WriteLine($"notch {notch}: offset {previous:F0} -> {now:F0} (extent {scroller.Extent.Height:F0})");
            }

            previous = now;
        }

        _output.WriteLine($"end offset {scroller.Offset.Y:F0}, extent {scroller.Extent.Height:F0}, bounces {bounces}");
        Assert.Equal(0, bounces);
        window.Close();
    });

    /// <summary>
    /// A long inbox alert pops up in the Inbox Alert dialog over the whole window. Its Close
    /// button must stay on screen however long the message is, and the message must scroll.
    /// Hosted the way MainWindow hosts it: a padded overlay with the dialog centred in it.
    /// </summary>
    [Fact]
    public Task ALongInboxAlertKeepsItsCloseButtonOnScreenAndScrolls() => Run(() =>
    {
        var closed = false;
        var viewModel = new Automaton.UI.ViewModels.ProviderShareNotificationDialogViewModel { OnClose = () => closed = true };
        var big = string.Join("\n", Enumerable.Range(0, 400).Select(i => $"Line {i}: a long report line from a watch that keeps going and going across the width."));
        viewModel.Show("A very long alert", big, countdownSeconds: 0, subtitle: "Inbox Alert");
        var dialog = new Automaton.UI.Views.ProviderShareNotificationDialog { DataContext = viewModel };
        var overlay = new Border
        {
            Padding = new Thickness(24),
            Child = new Border
            {
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                MinWidth = 360,
                MaxWidth = 540,
                Child = dialog
            }
        };
        var window = new Window { Width = 1000, Height = 700, Content = overlay };
        window.Show();
        Pump();

        var close = dialog.FindControl<Button>("CloseButton")!;
        var scroller = dialog.FindControl<ScrollViewer>("MessageScroller")!;
        var closeBottom = close.TranslatePoint(new Point(0, close.Bounds.Height), window)!.Value.Y;
        _output.WriteLine($"close bottom {closeBottom:F0} of {window.ClientSize.Height:F0}; message extent {scroller.Extent.Height:F0}, viewport {scroller.Viewport.Height:F0}");
        Assert.InRange(closeBottom, 1, window.ClientSize.Height);
        Assert.True(scroller.Extent.Height > scroller.Viewport.Height);

        var centre = scroller.TranslatePoint(new Point(scroller.Bounds.Width / 2, scroller.Bounds.Height / 2), window)!.Value;
        window.MouseWheel(centre, new Vector(0, -5));
        Pump();
        Assert.True(scroller.Offset.Y > 0);

        var closeCentre = close.TranslatePoint(new Point(close.Bounds.Width / 2, close.Bounds.Height / 2), window)!.Value;
        window.MouseDown(closeCentre, MouseButton.Left);
        window.MouseUp(closeCentre, MouseButton.Left);
        Pump();
        Assert.True(closed);

        // A short alert still sizes to its message rather than filling the window.
        viewModel.Show("Short", "Just one line.", countdownSeconds: 0, subtitle: "Inbox Alert");
        Pump();
        Assert.True(dialog.Bounds.Height < 400, $"dialog height {dialog.Bounds.Height}");
        window.Close();
    });

    /// <summary>
    /// Dragging the scrollbar through a chat as long and as uneven as the one that jittered
    /// (479 bubbles, one line to tens of thousands of pixels): the range never moves, and the
    /// view lands where the thumb was put.
    /// </summary>
    [Fact]
    public Task DraggingTheScrollbarThroughALongUnevenChatKeepsItsRangeSteady() => Run(() =>
    {
        const int count = 479;
        var random = new Random(479);
        var heights = Enumerable.Range(0, count).Select(_ => random.NextDouble() switch
        {
            < 0.05 => 8000.0 + random.Next(20000),
            < 0.30 => 300.0 + random.Next(900),
            _ => 40.0 + random.Next(80)
        }).ToArray();
        var items = new ItemsControl
        {
            ItemsSource = Enumerable.Range(0, count).ToArray(),
            ItemsPanel = (ITemplate<Panel?>)ChatItemsPanelConverter.Instance.Convert(count, typeof(ITemplate<Panel?>), null, System.Globalization.CultureInfo.InvariantCulture),
            ItemTemplate = new FuncDataTemplate<int>((index, _) => new Border { Height = heights[index] })
        };
        var scroller = new ScrollViewer { Content = items, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        var window = new Window { Width = 700, Height = 760, Content = scroller };
        using var scroll = new TranscriptScrollController(scroller, (_, _, _, _, _) => { });
        window.Show();
        scroll.Follow();
        Pump();

        Assert.IsType<StackPanel>(items.ItemsPanelRoot);
        var extent = scroller.Extent.Height;
        Assert.InRange(extent, heights.Sum() - 1, heights.Sum() + 1);

        // Take hold of the thumb, as a drag does; that stops following the newest message.
        var thumb = scroller.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.Thumb>()
            .First(candidate => candidate.FindAncestorOfType<Avalonia.Controls.Primitives.ScrollBar>()?.Orientation == Avalonia.Layout.Orientation.Vertical);
        var grip = thumb.TranslatePoint(new Point(thumb.Bounds.Width / 2, thumb.Bounds.Height / 2), window)!.Value;
        window.MouseDown(grip, MouseButton.Left);
        Pump();
        Assert.False(scroll.FollowTail);
        var maxOffset = extent - scroller.Viewport.Height;
        foreach (var fraction in new[] { 0.9, 0.7, 0.5, 0.31, 0.12, 0.0, 0.45, 0.83, 1.0 })
        {
            scroller.Offset = new Vector(0, maxOffset * fraction);
            Pump();
            Assert.InRange(scroller.Extent.Height, extent - 1, extent + 1);
            Assert.InRange(scroller.Offset.Y, maxOffset * fraction - 1, maxOffset * fraction + 1);
        }

        window.MouseUp(grip, MouseButton.Left);
        Pump();
        window.Close();
    });

    private static bool OnScreen(ItemsControl items, ScrollViewer scroller, int index)
    {
        var container = items.ContainerFromIndex(index);
        return container != null && container.IsEffectivelyVisible
            && container.TranslatePoint(new Point(0, 0), scroller) is { } top
            && top.Y < scroller.Viewport.Height && top.Y + container.Bounds.Height > 0;
    }

    private static async Task Run(Action test)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(NativeChatTestApp));
        await session.Dispatch(test, CancellationToken.None);
    }

    private static void Pump()
    {
        for (var i = 0; i < 8; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }
}
