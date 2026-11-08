using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Templates;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Automaton.UI.Controls;
using Automaton.UI.Converters;
using Automaton.UI.Models;
using Automaton.UI.Services;
using Xunit;


namespace Automaton.Desktop.Tests;

public sealed class NativeChatTestApp : Application
{
    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://Automaton.UI/"))
        {
            Source = new Uri("avares://Automaton.UI/Styles/ColorPalette.axaml")
        });
        Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://Automaton.UI/"))
        {
            Source = new Uri("avares://Automaton.UI/Styles/AppStyles.axaml")
        });
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<NativeChatTestApp>()
        .UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}

[Collection(AvaloniaHeadlessCollection.Name)]
public sealed class NativeChatTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task MarkdownRendersTableListsAndInlineFormatting(bool dark) => Run(() =>
    {
        Application.Current!.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
        var markdown = new MarkdownText
        {
            FontSize = 18,
            Text = """
                ## A formatted answer

                **Catalogue snapshot caching.** New `src/lib/catalog-snapshot/` loader.

                | Item | Qty | Price |
                | --- | ---: | ---: |
                | Test A | 2 | £12.50 |
                | Test B | 1 | £4.00 |
                | Test C | 5 | £0.99 |

                - First point
                - Second point
                  - Nested point
                - Third point

                3. Third step
                4. Fourth step

                A *small* paragraph with a [link](https://example.com).
                """
        };
        var window = new Window { Width = 760, Height = 720, Content = new Border { Padding = new Thickness(24), Child = markdown } };
        window.Show();
        Pump();
        var blocks = markdown.GetVisualDescendants().OfType<SelectableTextBlock>().ToList();
        Assert.Contains(blocks, b => b.Inlines?.OfType<Span>().Any(s => s.FontWeight == FontWeight.Bold) == true);
        Assert.Contains(blocks, b => b.Inlines?.OfType<Run>().Any(r => r.FontFamily?.Name.Contains("Consolas") == true) == true);
        var texts = blocks.Select(b => b.Inlines?.Text ?? b.Text).ToList();
        Assert.Contains("Item", texts);
        Assert.Equal(FontWeight.SemiBold, blocks.Single(b => b.Inlines?.Text == "Item").FontWeight);
        Assert.Contains("£12.50", texts);
        Assert.DoesNotContain(texts, t => t?.Contains("| ---") == true || t?.Contains("**Catalogue") == true);
        var markers = markdown.GetVisualDescendants().OfType<TextBlock>().Select(b => b.Text).ToList();
        Assert.Contains("•", markers);
        Assert.Contains("3.", markers);
        Assert.Contains("4.", markers);
        Assert.All(markdown.GetVisualDescendants().OfType<Border>().Where(b => b.Child is StackPanel && b.BorderThickness.Right == 1),
            b => Assert.True(b.Bounds.Width > 0));

        if (Environment.GetEnvironmentVariable("AUTOMATON_CHAT_PREVIEW") is { Length: > 0 } preview)
        {
            using var image = window.CaptureRenderedFrame();
            image!.Save(Path.ChangeExtension(preview, dark ? "dark.png" : "light.png"));
        }

        window.Close();
    });

    [Theory]
    [InlineData("**unfinished", "**unfinished")]
    [InlineData("<script>alert(1)</script>", "<script>alert(1)</script>")]
    [InlineData("A &amp; B", "A & B")]
    public Task MarkdownKeepsIncompleteStreamingTextAndLiteralHtml(string input, string expected) => Run(() =>
    {
        var markdown = new MarkdownText { Text = input };
        var panel = Assert.IsType<StackPanel>(markdown.Content);
        var text = Assert.IsType<SelectableTextBlock>(Assert.Single(panel.Children));
        Assert.Equal(expected, text.Inlines!.Text);
    });

    [Fact]
    public void TrimmingAroundHiddenBlocksPreservesParagraphsAndListIndentation()
    {
        var part = new DisplayMessagePart
        {
            Text = "\n\nFirst paragraph.\n\n- Item\n  - Nested\n\nLast paragraph.\n\n",
            TrimLeadingWhitespace = true,
            TrimTrailingWhitespace = true
        };
        Assert.Equal("First paragraph.\n\n- Item\n  - Nested\n\nLast paragraph.", part.DisplayText);
    }

    [Theory]
    [InlineData(18)]
    [InlineData(28)]
    [InlineData(36)]
    public Task PoemsRetainVerseLineBreaksAndSeparateStanzasAtEveryZoom(double fontSize) => Run(() =>
    {
        var stanzas = new[]
        {
            "The cache wakes before the shops do, counting\nwhat it kept from yesterday: a thousand prices,\na page of faces, still warm.",
            "By noon it forgets on purpose —\none key, then another — because the floor\nchanged a colour, and the truth had moved.",
            "At midnight it lets everything go,\nquietly, the way a shop puts up the shutters,\ntrusting the morning to bring it all back."
        };
        var markdown = new MarkdownText { FontSize = fontSize, Text = string.Join("\n\n", stanzas) };
        var window = new Window { Width = 1050, Height = 850, Content = new Border { Padding = new Thickness(24), Child = markdown } };
        window.Show();
        Pump();
        var panel = Assert.IsType<StackPanel>(markdown.Content);
        Assert.Equal(3, panel.Children.Count);
        for (var i = 0; i < stanzas.Length; i++)
        {
            var paragraph = Assert.IsType<SelectableTextBlock>(panel.Children[i]);
            Assert.Equal(stanzas[i], paragraph.Inlines!.Text);
            if (i > 0)
            {
                var previous = panel.Children[i - 1];
                Assert.True(paragraph.Bounds.Top - previous.Bounds.Bottom >= fontSize * 0.65);
            }
        }

        if (fontSize == 28 && Environment.GetEnvironmentVariable("AUTOMATON_POEM_PREVIEW") is { Length: > 0 } preview)
        {
            using var image = window.CaptureRenderedFrame();
            image!.Save(preview);
        }

        window.Close();
    });

    [Fact]
    public Task TranscriptFollowsAppendsDelayedGrowthAndViewportResize() => Run(() =>
    {
        using var chat = new TranscriptFixture();
        chat.Scroll.Follow();
        Pump();
        chat.AssertAtBottom();

        chat.Messages.Add(new Border { Height = 1100 });
        Pump();
        chat.AssertAtBottom();
        ((Border)chat.Messages[^1]).Height = 1600;
        chat.Scroll.RequestFollow();
        Pump();
        chat.AssertAtBottom();
        chat.Window.Height = 280;
        Pump();
        // Resizing alone does not start a correction loop. A new content request
        // can follow the tail again using the resized viewport.
        chat.Scroll.RequestFollow();
        Pump();
        chat.AssertAtBottom();
        Assert.True(chat.Scroll.FollowTail);
    });

    [Fact]
    public Task TreeFilterShowsMatchingDescendantsAndRestoresOriginalExpansion() => Run(() =>
    {
        var welcome = new MenuItemModel("Welcome", new PathGeometry(), "Welcome");
        var projects = new MenuItemModel("Projects", new PathGeometry(), "Projects");
        var project = new MenuItemModel("WebUX", new PathGeometry(), "Project");
        var match = new MenuItemModel("Write a poem", new PathGeometry(), "ProjectThread");
        var other = new MenuItemModel("Fix checkout", new PathGeometry(), "ProjectThread");
        project.Children.Add(match);
        project.Children.Add(other);
        projects.Children.Add(project);
        var roots = new ObservableCollection<MenuItemModel> { welcome, projects };
        using var filter = new NavigationTreeFilter(roots) { Text = " POEM " };
        Assert.True(projects.IsVisibleInNavigationFilter);
        Assert.True(project.IsVisibleInNavigationFilter);
        Assert.True(match.IsVisibleInNavigationFilter);
        Assert.False(other.IsVisibleInNavigationFilter);
        Assert.True(projects.IsExpandedInNavigation);
        Assert.True(project.IsExpandedInNavigation);
        Assert.False(project.IsExpanded);

        filter.Text = "WebUX";
        Assert.True(other.IsVisibleInNavigationFilter);
        filter.Text = string.Empty;
        Assert.True(welcome.IsVisibleInNavigationFilter);
        Assert.False(project.IsExpandedInNavigation);
        Assert.Same(welcome, roots[0]);
        Assert.Equal(new[] { match, other }, project.Children);
    });

    [Fact]
    public Task TreeFilterRechecksNewAndRenamedItemsWithoutChangingSourceCollections() => Run(() =>
    {
        var root = new MenuItemModel("Projects", new PathGeometry(), "Projects");
        var roots = new ObservableCollection<MenuItemModel> { root };
        using var filter = new NavigationTreeFilter(roots) { Text = "Blender" };
        Assert.False(root.IsVisibleInNavigationFilter);
        var child = new MenuItemModel("Blender", new PathGeometry(), "Project");
        root.Children.Add(child);
        Pump();
        Assert.True(root.IsVisibleInNavigationFilter);
        Assert.True(child.IsVisibleInNavigationFilter);
        child.Label = "Other project";
        Pump();
        Assert.False(root.IsVisibleInNavigationFilter);
        Assert.Single(roots);
        Assert.Same(child, Assert.Single(root.Children));
    });

    [Fact]
    public Task ReadingOlderContentCancelsQueuedFollowingUntilExplicitlyResumed() => Run(() =>
    {
        using var chat = new TranscriptFixture();
        chat.Scroll.Follow();
        Pump();
        chat.Scroll.RequestFollow();
        chat.Window.MouseWheel(new Point(100, 100), new Vector(0, 8));
        Pump();
        Assert.False(chat.Scroll.FollowTail);
        var offset = chat.Scroller.Offset.Y;
        chat.Messages.Add(new Border { Height = 800 });
        chat.Scroll.RequestFollow();
        Pump();
        Assert.False(chat.Scroll.FollowTail);
        Assert.InRange(chat.Scroller.Offset.Y, offset - 1, offset + 1);

        chat.Scroll.Follow();
        Pump();
        chat.AssertAtBottom();
    });

    [Fact]
    public Task SwitchingSessionInvalidatesOldQueuedScrollRequests() => Run(() =>
    {
        using var chat = new TranscriptFixture();
        chat.Scroll.Follow();
        chat.Scroll.RequestFollow();
        chat.Scroll.Restore(false, 120);
        Pump();
        Assert.False(chat.Scroll.FollowTail);
        Assert.InRange(chat.Scroller.Offset.Y, 119, 121);
    });

    [Fact]
    public Task APanelCorrectionWhileFollowingReturnsToTheBottom() => Run(() =>
    {
        using var chat = new TranscriptFixture();
        chat.Scroll.Follow();
        Pump();
        // The virtual panel re-estimating, or a bubble growing late, moves the view off the
        // bottom while the reader is following. Left there, that was the bounce (8 Nov 2026):
        // the chat sat in the middle until the next streamed token.
        chat.Scroller.Offset -= new Vector(0, 100);
        Pump();
        Assert.True(chat.Scroll.FollowTail);
        chat.AssertAtBottom();
    });

    [Fact]
    public Task APanelThatNeverSettlesCannotKeepTheTranscriptScrolling() => Run(() =>
    {
        using var chat = new TranscriptFixture();
        chat.Scroll.Follow();
        Pump();

        // Every layout pulls the view up again, as an estimate that never converges would.
        var corrections = 0;
        void PullUp(object? sender, EventArgs e)
        {
            if (chat.Scroller.Extent.Height - chat.Scroller.Viewport.Height - chat.Scroller.Offset.Y < 50)
            {
                corrections++;
                chat.Scroller.Offset -= new Vector(0, 100);
            }
        }

        chat.Scroller.LayoutUpdated += PullUp;
        for (var i = 0; i < 40; i++)
        {
            Pump();
        }

        var settled = corrections;
        Pump();
        Pump();
        chat.Scroller.LayoutUpdated -= PullUp;
        Assert.Equal(settled, corrections);
        Assert.True(chat.Scroll.FollowTail);

        // The next real content change still follows.
        chat.Messages.Add(new Border { Height = 200 });
        Pump();
        chat.AssertAtBottom();
    });

    [Fact]
    public Task PassiveAnchorCorrectionsCannotResumeFollowingAfterUserScrolledUp() => Run(() =>
    {
        using var chat = new TranscriptFixture();
        chat.Scroll.Follow();
        Pump();
        chat.Window.MouseWheel(new Point(100, 100), new Vector(0, 8));
        Pump();
        Assert.False(chat.Scroll.FollowTail);

        // A virtual panel may coerce the offset to its newly estimated end. That
        // is not a user decision to resume following the conversation.
        chat.Scroller.ScrollToEnd();
        Pump();
        Assert.False(chat.Scroll.FollowTail);
        var offset = chat.Scroller.Offset.Y;
        chat.Messages.Add(new Border { Height = 1000 });
        Pump();
        Assert.False(chat.Scroll.FollowTail);
        Assert.InRange(chat.Scroller.Offset.Y, offset - 1, offset + 1);
    });

    [Fact]
    public Task LongMarkdownTranscriptStaysVirtualizedAndStopsRebuildingWhenSettled() => Run(() =>
    {
        var created = 0;
        var items = new ItemsControl
        {
            ItemsSource = Enumerable.Range(0, 1000).ToArray(),
            ItemsPanel = (ITemplate<Panel?>)ChatItemsPanelConverter.Instance.Convert(1000, typeof(ITemplate<Panel?>), null, System.Globalization.CultureInfo.InvariantCulture),
            ItemTemplate = new FuncDataTemplate<int>((index, _) =>
            {
                created++;
                return new MarkdownText
                {
                    FontSize = 18,
                    Text = $"## Response {index}\n\n**Details** with `inline code`.\n\n"
                        + string.Join("\n\n", Enumerable.Repeat("A paragraph with several lines of text that wraps across the available viewport width.", 1 + index % 9))
                        + "\n\n| Item | Qty | Price |\n| --- | ---: | ---: |\n| Test | 2 | £12.50 |"
                };
            })
        };
        var scroller = new ScrollViewer
        {
            Content = items,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled
        };
        var window = new Window { Width = 700, Height = 450, Content = scroller };
        using var scroll = new TranscriptScrollController(scroller, (_, _, _, _, _) => { });
        window.Show();
        scroll.Follow();
        var inputHandled = false;
        Dispatcher.UIThread.Post(() => inputHandled = true, DispatcherPriority.Input);
        Pump();
        Assert.True(inputHandled);
        Assert.InRange(scroller.Extent.Height - scroller.Viewport.Height - scroller.Offset.Y, -1, 1);
        Assert.InRange(created, 1, 100);
        var settled = created;
        Pump();
        Assert.Equal(settled, created);
        window.Close();
    });

    [Fact]
    public Task NormalTranscriptScrollbarRangeRemainsConstantAcrossDifferentSizedMessages() => Run(() =>
    {
        var items = new ItemsControl
        {
            ItemsSource = Enumerable.Range(0, 80).ToArray(),
            ItemsPanel = (ITemplate<Panel?>)ChatItemsPanelConverter.Instance.Convert(80, typeof(ITemplate<Panel?>), null, System.Globalization.CultureInfo.InvariantCulture),
            ItemTemplate = new FuncDataTemplate<int>((index, _) => new Border { Height = index % 5 == 0 ? 1500 : 40 })
        };
        var scroller = new ScrollViewer { Content = items };
        var window = new Window { Width = 700, Height = 450, Content = scroller };
        window.Show();
        Pump();
        Assert.IsType<StackPanel>(items.ItemsPanelRoot);
        var extent = scroller.Extent.Height;
        var maxOffset = extent - scroller.Viewport.Height;
        foreach (var fraction in new[] { 0.25, 0.5, 0.75, 1, 0.75, 0.5, 0.25, 0 })
        {
            scroller.Offset = new Vector(0, maxOffset * fraction);
            Pump();
            Assert.InRange(scroller.Extent.Height, extent - 1, extent + 1);
            Assert.InRange(scroller.Offset.Y, maxOffset * fraction - 1, maxOffset * fraction + 1);
        }

        window.Close();
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task DraggingScrollbarUpKeepsReadingPositionDuringNewMessages(bool deferred) => Run(() =>
    {
        using var chat = new TranscriptFixture();
        chat.Scroller.IsDeferredScrollingEnabled = deferred;
        chat.Scroll.Follow();
        Pump();
        var bar = chat.Scroller.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ScrollBar>()
            .Single(b => b.Orientation == Avalonia.Layout.Orientation.Vertical && b.IsVisible);
        var thumb = bar.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.Thumb>().Single();
        var start = thumb.TranslatePoint(new Point(thumb.Bounds.Width / 2, thumb.Bounds.Height / 2), chat.Window)!.Value;
        chat.Scroll.RequestFollow();
        chat.Window.MouseMove(start);
        chat.Window.MouseDown(start, MouseButton.Left);
        Pump();
        // Layout can run while the thumb is held at the bottom, before its first movement.
        chat.Window.Width -= 20;
        Pump();
        chat.Window.MouseMove(start - new Vector(0, 120));
        Pump();
        chat.Window.MouseUp(start - new Vector(0, 120), MouseButton.Left);
        Pump();
        Assert.False(chat.Scroll.FollowTail);
        Assert.True(chat.Scroller.Extent.Height - chat.Scroller.Viewport.Height - chat.Scroller.Offset.Y > 100);
        var offset = chat.Scroller.Offset.Y;
        chat.Messages.Add(new Border { Height = 500 });
        chat.Scroll.RequestFollow();
        Pump();
        Assert.False(chat.Scroll.FollowTail);
        Assert.InRange(chat.Scroller.Offset.Y, offset - 1, offset + 1);

    });

    private static async Task Run(Action test)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(NativeChatTestApp));
        await session.Dispatch(test, CancellationToken.None);
    }

    private static void Pump()
    {
        // Headless drawing uses an explicit timer tick; exercise several virtualization/layout passes.
        for (var i = 0; i < 8; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    private sealed class TranscriptFixture : IDisposable
    {
        public ObservableCollection<Control> Messages { get; } = new();
        public ScrollViewer Scroller { get; }
        public Window Window { get; }
        public TranscriptScrollController Scroll { get; }

        public TranscriptFixture()
        {
            for (var i = 0; i < 80; i++)
            {
                Messages.Add(new Border { Height = 30 + (i % 5) * 20 });
            }

            var items = new ItemsControl
            {
                ItemsSource = Messages,
                ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel())
            };
            Scroller = new ScrollViewer { Content = items, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
            Window = new Window { Width = 600, Height = 420, Content = Scroller };
            Scroll = new TranscriptScrollController(Scroller, (_, _, _, _, _) => { });
            Messages.CollectionChanged += (_, _) => Scroll.RequestFollow();
            Window.Show();
            Pump();
        }

        public void AssertAtBottom() => Assert.InRange(Scroller.Extent.Height - Scroller.Viewport.Height - Scroller.Offset.Y, -1, 1);

        public void Dispose()
        {
            Scroll.Dispose();
            Window.Close();
        }
    }
}
