using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Automaton.Core.Services;
using PuppeteerSharp;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Terminal.Gui;
using TAttribute = Terminal.Gui.Attribute;

namespace Automaton.Cli.Views;

/// <summary>
/// A Terminal.Gui view that renders Chrome/Chromium content using the Carbonyl algorithm.
/// Carbonyl renders browser pixels into terminal cells using Unicode block characters and colors.
/// </summary>
public class CarbonylView : View
{
    private IBrowser? _browser;
    private IPage? _page;
    private bool _isLoading;
    private string _title = "Carbonyl Browser";
    private CancellationTokenSource? _renderCts;
    
    // Terminal cell size in pixels (Carbonyl uses 2x4)
    private const int CellWidth = 2;
    private const int CellHeight = 4;
    
    // Cached cells for rendering
    private TerminalCell[,]? _cells;
    private int _cols;
    private int _rows;
    
    // Navigation history
    private readonly List<string> _history = new();
    private int _historyIndex = -1;
    
    // LUMA coefficients for grayscale conversion
    private const float LumaR = 0.299f;
    private const float LumaG = 0.587f;
    private const float LumaB = 0.114f;

    public CarbonylView()
    {
        CanFocus = true;
        WantContinuousButtonPressed = true;
        
        // Initialize BrowserFetcher to download Chrome if needed
        _ = new BrowserFetcher();
    }

    public bool IsLoading => _isLoading;
    public string Title => _title;
    
    /// <summary>
    /// Opens a URL in the browser view
    /// </summary>
    public async Task OpenAsync(string url, CancellationToken cancellationToken = default)
    {
        await EnsureBrowserAsync(cancellationToken);
        
        if (_page != null)
        {
            // Track history
            if (_historyIndex < _history.Count - 1)
            {
                _history.RemoveRange(_historyIndex + 1, _history.Count - _historyIndex - 1);
            }
            _history.Add(url);
            _historyIndex = _history.Count - 1;
            
            _isLoading = true;
            SetNeedsDisplay();
            try
            {
                await _page.GoToAsync(url, waitUntil: WaitUntilNavigation.Load);
                _title = await _page.GetTitleAsync() ?? url;
                await CaptureAndRenderAsync();
            }
            finally
            {
                _isLoading = false;
                SetNeedsDisplay();
            }
        }
    }
    
    /// <summary>
    /// Navigates back in history
    /// </summary>
    public async Task GoBackAsync(CancellationToken cancellationToken = default)
    {
        if (_historyIndex > 0)
        {
            _historyIndex--;
            await OpenAsync(_history[_historyIndex], cancellationToken);
        }
    }
    
    /// <summary>
    /// Navigates forward in history
    /// </summary>
    public async Task GoForwardAsync(CancellationToken cancellationToken = default)
    {
        if (_historyIndex < _history.Count - 1)
        {
            _historyIndex++;
            await OpenAsync(_history[_historyIndex], cancellationToken);
        }
    }
    
    /// <summary>
    /// Reloads the current page
    /// </summary>
    public async Task ReloadAsync(CancellationToken cancellationToken = default)
    {
        if (_page != null && _historyIndex >= 0 && _historyIndex < _history.Count)
        {
            await OpenAsync(_history[_historyIndex], cancellationToken);
        }
    }
    
    /// <summary>
    /// Evaluates JavaScript in the page
    /// </summary>
    public async Task<string> EvaluateAsync(string script, CancellationToken cancellationToken = default)
    {
        if (_page == null) return "null";
        
        try
        {
            var result = await _page.EvaluateFunctionAsync<string>($"() => {script}");
            return result ?? "null";
        }
        catch (Exception ex)
        {
            return $"/* Error: {ex.Message} */";
        }
    }

    private async Task EnsureBrowserAsync(CancellationToken cancellationToken)
    {
        if (_browser != null && _browser.IsConnected)
        {
            return;
        }

        if (_browser != null)
        {
            try { await _browser.CloseAsync(); } catch (Exception ex) { AutomatonDebug.LogError("Exception in EnsureBrowserAsync(): " + ex.Message + ex.InnerException + ex.StackTrace); }
            _browser = null;
        }

        var launchOptions = new LaunchOptions
        {
            Headless = true,
            Args = new[]
            {
                "--no-sandbox",
                "--disable-setuid-sandbox",
                "--disable-dev-shm-usage",
                "--disable-gpu"
            },
            ExecutablePath = GetChromePath()
        };

        _browser = await Puppeteer.LaunchAsync(launchOptions);
        
        if (_page != null)
        {
            try { await _page.CloseAsync(); } catch (Exception ex) { AutomatonDebug.LogError("Exception in EnsureBrowserAsync(): " + ex.Message + ex.InnerException + ex.StackTrace); }
        }
        
        _page = await _browser.NewPageAsync();
        
        // Handle console messages from the page
        _page.Console += (sender, args) =>
        {
            // Could log to a console view if needed
        };
        
        // Handle page events
        _page.Load += async (sender, args) =>
        {
            _title = await _page.GetTitleAsync() ?? "Untitled";
            await CaptureAndRenderAsync();
        };
    }

    private async Task CaptureAndRenderAsync()
    {
        if (_page == null || Frame.Width <= 0 || Frame.Height <= 0)
        {
            return;
        }
        
        _renderCts?.Cancel();
        _renderCts = new CancellationTokenSource();
        
        try
        {
            // Calculate viewport based on view size
            var viewportWidth = Math.Max(Frame.Width * CellWidth, 1);
            var viewportHeight = Math.Max(Frame.Height * CellHeight, 1);
            
            await _page.SetViewportAsync(new ViewPortOptions
            {
                Width = viewportWidth,
                Height = viewportHeight
            });
            
            // Capture screenshot as PNG
            var screenshot = await _page.ScreenshotDataAsync(new ScreenshotOptions
            {
                Type = ScreenshotType.Png,
                FullPage = false
            });
            
            // Process and render
            ProcessAndRender(screenshot);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Capture error: {ex.Message}");
        }
    }

    private void ProcessAndRender(byte[] pngData)
    {
        // Decode PNG and extract pixels
        var pixels = DecodePngToRgba(pngData);
        if (pixels == null) return;
        
        _cols = Math.Min(Frame.Width, pixels.GetLength(1) / CellWidth);
        _rows = Math.Min(Frame.Height, pixels.GetLength(0) / CellHeight);
        
        _cells = new TerminalCell[_rows, _cols];
        
        for (int row = 0; row < _rows; row++)
        {
            for (int col = 0; col < _cols; col++)
            {
                var px = col * CellWidth;
                var py = row * CellHeight;
                
                // Sample 4 quadrants (each 1x2 pixels)
                var q0 = GetQuadrantColor(pixels, px, py, CellWidth);
                var q1 = GetQuadrantColor(pixels, px + 1, py, CellWidth);
                var q2 = GetQuadrantColor(pixels, px + 1, py + 2, CellWidth);
                var q3 = GetQuadrantColor(pixels, px, py + 2, CellWidth);
                
                // Binarize the quadrant
                var (ch, bg, fg) = BinarizeQuadrant(q0, q1, q2, q3);
                
                _cells[row, col] = new TerminalCell
                {
                    Character = ch,
                    Foreground = fg,
                    Background = bg
                };
            }
        }
        
        SetNeedsDisplay();
    }

    private (byte r, byte g, byte b) GetQuadrantColor(byte[,,] pixels, int x, int y, int stride)
    {
        // Average the quadrant pixels (simplified - just take center pixel)
        var pixelX = Math.Min(x, pixels.GetLength(1) - 1);
        var pixelY = Math.Min(y, pixels.GetLength(0) - 1);
        
        return (pixels[pixelY, pixelX, 0], pixels[pixelY, pixelX, 1], pixels[pixelY, pixelX, 2]);
    }

    private (string character, (byte r, byte g, byte b) bg, (byte r, byte g, byte b) fg) BinarizeQuadrant(
        (byte r, byte g, byte b) q0,
        (byte r, byte g, byte b) q1,
        (byte r, byte g, byte b) q2,
        (byte r, byte g, byte b) q3)
    {
        // Step 1: Convert to luminance
        float a = q0.r * LumaR + q0.g * LumaG + q0.b * LumaB;
        float b = q1.r * LumaR + q1.g * LumaG + q1.b * LumaB;
        float c = q2.r * LumaR + q2.g * LumaG + q2.b * LumaB;
        float d = q3.r * LumaR + q3.g * LumaG + q3.b * LumaB;
        
        // Step 2: Find luminance middlepoint
        float min = Math.Min(Math.Min(a, b), Math.Min(c, d));
        float max = Math.Max(Math.Max(a, b), Math.Max(c, d));
        float mid = min + (max - min) / 2.0f;
        
        // Step 3: Create 4-bit pattern
        int pattern = 0;
        if (a > mid) pattern |= 1 << 0;
        if (b > mid) pattern |= 1 << 1;
        if (c > mid) pattern |= 1 << 2;
        if (d > mid) pattern |= 1 << 3;
        
        // Average colors for each half
        var fg = ((byte)((a + b) / 2), (byte)((q0.g + q1.g) / 2), (byte)((q0.b + q1.b) / 2));
        var bg = ((byte)((c + d) / 2), (byte)((q2.g + q3.g) / 2), (byte)((q2.b + q3.b) / 2));
        
        // Select Unicode character based on pattern
        string ch = pattern switch
        {
            0b0000 => " ",
            0b0001 => "▖",
            0b0010 => "▗",
            0b0011 => "▄",
            0b0100 => "▝",
            0b0101 => "▞",
            0b0110 => "▐",
            0b0111 => "▘",
            0b1000 => "▘",
            0b1001 => "▌",
            0b1010 => "▚",
            0b1011 => "▝",
            0b1100 => "▄",
            0b1101 => "▗",
            0b1110 => "▖",
            0b1111 => "█",
            _ => " "
        };
        
        return (ch, bg, fg);
    }

    public override void Redraw(Rect bounds)
    {
        if (_cells == null)
        {
            // Draw loading or empty state
            var centerX = Frame.Width / 2 - 10;
            var centerY = Frame.Height / 2;
            
            Driver.SetAttribute(ColorScheme.Normal);
            Move(0, 0);
            Driver.AddStr(new string('▀', Math.Min(Frame.Width, 80)));
            
            var message = _isLoading ? "Loading..." : "Press Enter to open URL";
            var msgX = Math.Max(0, (Frame.Width - message.Length) / 2);
            var msgY = Frame.Height / 2;
            
            Move(msgX, msgY);
            Driver.AddStr(message);
            
            Move(0, Frame.Height - 1);
            Driver.AddStr(new string('▄', Math.Min(Frame.Width, 80)));
            return;
        }
        
        for (int row = 0; row < Math.Min(_rows, bounds.Height); row++)
        {
            for (int col = 0; col < Math.Min(_cols, bounds.Width); col++)
            {
                var cell = _cells[row, col];
                
                // Set foreground and background colors using Terminal.Gui's color system
                var fgColor = FindClosestColor(cell.Foreground);
                var bgColor = FindClosestColor(cell.Background);
                
                Driver.SetAttribute(TAttribute.Make(fgColor, bgColor));
                
                Move(col, row);
                Driver.AddStr(cell.Character);
            }
        }
    }

    public override bool ProcessKey(KeyEvent keyEvent)
    {
        switch (keyEvent.Key)
        {
            case Key.Enter:
                // Could open URL dialog here
                return true;
                
            case Key.Esc:
                return true;
                
            default:
                return base.ProcessKey(keyEvent);
        }
    }

    private static Terminal.Gui.Color FindClosestColor((byte r, byte g, byte b) color)
    {
        // Simple grayscale mapping - could be enhanced for full color
        var gray = (color.r + color.g + color.b) / 3;
        
        if (gray < 64) return Terminal.Gui.Color.Black;
        if (gray < 128) return Terminal.Gui.Color.DarkGray;
        if (gray < 192) return Terminal.Gui.Color.Gray;
        return Terminal.Gui.Color.White;
    }

    /// <summary>
    /// Simple PNG decoder using ImageSharp.
    /// </summary>
    private static byte[,,]? DecodePngToRgba(byte[] pngData)
    {
        try
        {
            using var image = Image.Load<Rgba32>(pngData);
            image.ProcessPixelRows(accessor =>
            {
                // Already loaded - accessor not needed
            });
            
            var pixels = new byte[image.Height, image.Width, 4];
            for (int y = 0; y < image.Height; y++)
            {
                for (int x = 0; x < image.Width; x++)
                {
                    var pixel = image[x, y];
                    pixels[y, x, 0] = pixel.R;
                    pixels[y, x, 1] = pixel.G;
                    pixels[y, x, 2] = pixel.B;
                    pixels[y, x, 3] = pixel.A;
                }
            }
            
            return pixels;
        }
        catch
        {
            return null;
        }
    }

    private static string GetChromePath()
    {
        var paths = new[]
        {
            "/usr/bin/google-chrome",
            "/usr/bin/google-chrome-stable",
            "/usr/bin/chromium",
            "/usr/bin/chromium-browser"
        };

        foreach (var path in paths)
        {
            if (File.Exists(path))
            {
                return path;
            }
        }

        return string.Empty;
    }

    public void Close()
    {
        _renderCts?.Cancel();
        
        try { _page?.CloseAsync().Wait(TimeSpan.FromSeconds(2)); } catch (Exception ex) { AutomatonDebug.LogError("Exception in Close(): " + ex.Message + ex.InnerException + ex.StackTrace); }
        try { _browser?.CloseAsync().Wait(TimeSpan.FromSeconds(5)); } catch (Exception ex) { AutomatonDebug.LogError("Exception in Close(): " + ex.Message + ex.InnerException + ex.StackTrace); }
        
        _page = null;
        _browser = null;
    }
    
    private struct TerminalCell
    {
        public string Character { get; set; }
        public (byte r, byte g, byte b) Foreground { get; set; }
        public (byte r, byte g, byte b) Background { get; set; }
    }
}
