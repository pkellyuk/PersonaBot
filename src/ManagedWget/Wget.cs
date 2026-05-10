using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace ManagedWget;

/// <summary>
/// Fully managed C# wget-like HTTP download utility.
/// Uses HttpClient for cross-platform compatibility.
/// </summary>
public static class Wget
{
    private static readonly HttpClient _httpClient = new HttpClient
    {
        Timeout = TimeSpan.FromMinutes(5),
        MaxResponseContentBufferSize = 50 * 1024 * 1024 // 50MB buffer
    };

    /// <summary>
    /// Downloads a file from a URL to a local path.
    /// </summary>
    /// <param name="url">The URL to download from</param>
    /// <param name="outputPath">The local path to save the file</param>
    /// <param name="cancellationToken">Optional cancellation token</param>
    /// <returns>The path where the file was saved</returns>
    public static async Task<string> DownloadAsync(string url, string? outputPath = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(url))
            throw new ArgumentNullException(nameof(url));

        var uri = new Uri(url);
        outputPath ??= Path.Combine(Directory.GetCurrentDirectory(), Path.GetFileName(uri.LocalPath));

        // Create directories if they don't exist
        var directory = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
        }

        Console.WriteLine($"Downloading {url} to {outputPath}...");

        using var response = await _httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();

        using var stream = await response.Content.ReadAsStreamAsync();
        using var fileStream = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None, 8192, true);

        await stream.CopyToAsync(fileStream, 8192, cancellationToken);

        Console.WriteLine($"Downloaded {Path.GetFileName(outputPath)} ({new FileInfo(outputPath).Length} bytes)");
        return outputPath;
    }

    /// <summary>
    /// Downloads the content of a URL as a string.
    /// </summary>
    /// <param name="url">The URL to download from</param>
    /// <param name="cancellationToken">Optional cancellation token</param>
    /// <returns>The downloaded content as a string</returns>
    public static async Task<string> DownloadStringAsync(string url, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(url))
            throw new ArgumentNullException(nameof(url));

        Console.WriteLine($"Fetching {url}...");
        using var response = await _httpClient.GetAsync(url, cancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync();
    }

    /// <summary>
    /// Downloads a file from a URL to a byte array.
    /// </summary>
    /// <param name="url">The URL to download from</param>
    /// <param name="cancellationToken">Optional cancellation token</param>
    /// <returns>The downloaded content as a byte array</returns>
    public static async Task<byte[]> DownloadBytesAsync(string url, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(url))
            throw new ArgumentNullException(nameof(url));

        Console.WriteLine($"Fetching {url} as bytes...");
        using var response = await _httpClient.GetAsync(url, cancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsByteArrayAsync();
    }
}
