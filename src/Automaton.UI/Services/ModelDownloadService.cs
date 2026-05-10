using System;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using Automaton.Core.Services;

namespace Automaton.UI.Services;

/// <summary>
/// Service for downloading speech-to-text models with progress tracking
/// </summary>
public partial class ModelDownloadService : ObservableObject
{
    private static readonly HttpClient _httpClient = new HttpClient
    {
        Timeout = TimeSpan.FromMinutes(30)
    };

    private CancellationTokenSource? _cancellationTokenSource;
    
    [ObservableProperty]
    private bool _isDownloading;
    
    [ObservableProperty]
    private double _progress; // 0-100
    
    [ObservableProperty]
    private string _statusText = "";
    
    [ObservableProperty]
    private long _bytesDownloaded;
    
    [ObservableProperty]
    private long _totalBytes;
    
    [ObservableProperty]
    private bool _downloadComplete;
    
    [ObservableProperty]
    private string? _errorMessage;

    [ObservableProperty]
    private string _downloadPath = "";

    public event EventHandler? DownloadCompleted;
    public event EventHandler<string>? DownloadFailed;

    public string DownloadedSizeDisplay => FormatSize(BytesDownloaded);
    public string TotalSizeDisplay => FormatSize(TotalBytes);
    public string ProgressDisplay => $"{DownloadedSizeDisplay} / {TotalSizeDisplay}";

    private static string FormatSize(long bytes)
    {
        if (bytes == 0) return "0 B";
        string[] suffixes = { "B", "KB", "MB", "GB" };
        int i = 0;
        double size = bytes;
        while (size >= 1024 && i < suffixes.Length - 1)
        {
            size /= 1024;
            i++;
        }
        return $"{size:F1} {suffixes[i]}";
    }

    public async Task DownloadModelAsync(SpeechToTextProviderInfo provider)
    {
        if (string.IsNullOrEmpty(provider.ModelDownloadUrl))
        {
            ErrorMessage = "No download URL configured for this provider";
            DownloadFailed?.Invoke(this, ErrorMessage);
            return;
        }

        // Cancel any existing download
        CancelDownload();

        IsDownloading = true;
        DownloadComplete = false;
        ErrorMessage = null;
        Progress = 0;
        BytesDownloaded = 0;
        TotalBytes = provider.ModelSizeBytes;
        StatusText = "Starting download...";

        _cancellationTokenSource = new CancellationTokenSource();
        var token = _cancellationTokenSource.Token;

        try
        {
            var downloadPath = GetModelDownloadPath(provider.Provider);
            var tempPath = downloadPath + ".tmp";
            
            // Store the download path for the UI
            DownloadPath = downloadPath;

            // Ensure directory exists
            var directory = Path.GetDirectoryName(downloadPath);
            if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
            {
                Directory.CreateDirectory(directory);
            }

            AutomatonDebug.Log($"[ModelDownload] Downloading {provider.Name} model to {downloadPath}");
            StatusText = $"Downloading {provider.Name} model...";

            using var response = await _httpClient.GetAsync(
                provider.ModelDownloadUrl,
                HttpCompletionOption.ResponseHeadersRead,
                token);

            response.EnsureSuccessStatusCode();

            TotalBytes = response.Content.Headers.ContentLength ?? provider.ModelSizeBytes;
            OnPropertyChanged(nameof(TotalSizeDisplay));

            var contentStream = await response.Content.ReadAsStreamAsync(token);
            var fileStream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 8192, true);

            var buffer = new byte[8192];
            long totalBytesRead = 0;
            int bytesRead;

            try
            {
                while ((bytesRead = await contentStream.ReadAsync(buffer, token)) > 0)
                {
                    await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead), token);
                    totalBytesRead += bytesRead;

                    BytesDownloaded = totalBytesRead;
                    Progress = TotalBytes > 0 ? (double)totalBytesRead / TotalBytes * 100 : 0;
                    StatusText = $"Downloading... {ProgressDisplay}";
                }

                // Flush and close streams before moving file
                await fileStream.FlushAsync();
                fileStream.Close();
                contentStream.Close();
                fileStream.Dispose();
                contentStream.Dispose();
                
                // Give OS time to release file handles
                await Task.Delay(200);
                GC.Collect();
                GC.WaitForPendingFinalizers();
                await Task.Delay(100);

                // Verify download
                var fileInfo = new FileInfo(tempPath);
                if (fileInfo.Exists && fileInfo.Length > 0)
                {
                    // Move temp file to final location with retry logic
                    // This handles cases where the file might still be locked
                    await MoveFileWithRetryAsync(tempPath, downloadPath, maxRetries: 5, retryDelayMs: 1000);

                    // Extract zip archive if applicable (Vosk provides a zip)
                    if (provider.Provider == SpeechToTextProvider.Vosk && File.Exists(downloadPath))
                    {
                        await ExtractZipModelAsync(downloadPath, provider.Provider);
                    }

                    DownloadComplete = true;
                    Progress = 100;
                    StatusText = $"{provider.Name} model downloaded successfully!";
                    AutomatonDebug.Log($"[ModelDownload] Download complete: {downloadPath} ({FormatSize(fileInfo.Length)})");
                    DownloadCompleted?.Invoke(this, EventArgs.Empty);
                }
                else
                {
                    throw new Exception("Downloaded file is empty or invalid");
                }
            }
            catch (IOException)
            {
                // File in use or other IO error during read/write
                throw;
            }
        }
        catch (OperationCanceledException)
        {
            StatusText = "Download cancelled";
            // Clean up temp file
            var tempPath = GetModelDownloadPath(provider.Provider) + ".tmp";
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch (Exception ex) { AutomatonDebug.LogError("Exception in download cancellation cleanup: " + ex.Message + ex.InnerException + ex.StackTrace); }
            }
            AutomatonDebug.LogWarning("[ModelDownload] Download cancelled");
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Download failed: {ex.Message}";
            StatusText = ErrorMessage;
            AutomatonDebug.LogError($"[ModelDownload] Error: {ex.Message}");
            DownloadFailed?.Invoke(this, ErrorMessage);
            
            // Clean up temp file on failure
            var tempPath = GetModelDownloadPath(provider.Provider) + ".tmp";
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch (Exception exx) { AutomatonDebug.LogError("Exception in download failure cleanup: " + exx.Message + exx.InnerException + exx.StackTrace); }
            }
        }
        finally
        {
            IsDownloading = false;
            _cancellationTokenSource?.Dispose();
            _cancellationTokenSource = null;
        }
    }

    public void CancelDownload()
    {
        _cancellationTokenSource?.Cancel();
    }

    public static string GetModelDownloadPath(SpeechToTextProvider provider)
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var modelsDir = Path.Combine(appData, "Automaton", "Models");
        
        return provider switch
        {
            SpeechToTextProvider.Vosk => Path.Combine(modelsDir, "vosk-model-small-en-us-0.15"),
            SpeechToTextProvider.Whisper => Path.Combine(modelsDir, "whisper-tiny.bin"),
            _ => Path.Combine(modelsDir, provider.ToString())
        };
    }

    public static bool IsModelDownloaded(SpeechToTextProvider provider)
    {
        var path = GetModelDownloadPath(provider);
        return Directory.Exists(path) || File.Exists(path);
    }

    private static async Task ExtractZipModelAsync(string zipPath, SpeechToTextProvider provider)
    {
        try
        {
            // The download saves as .zip, so add extension for the check and extraction
            var actualZipPath = zipPath + ".zip";

            AutomatonDebug.Log($"[ModelDownload] ExtractZipModelAsync: zipPath={zipPath}, actualZipPath={actualZipPath}");

            // Verify the zip file exists
            if (!File.Exists(actualZipPath))
            {
                AutomatonDebug.Log($"[ModelDownload] Zip file not found: {actualZipPath}");
                return;
            }

            var fileInfo = new FileInfo(actualZipPath);
            AutomatonDebug.Log($"[ModelDownload] Zip file size: {fileInfo.Length} bytes");

            // Extract to the parent directory (Vosk zip root is the model folder itself)
            var parentDir = Path.GetDirectoryName(zipPath);
            if (string.IsNullOrEmpty(parentDir))
            {
                AutomatonDebug.Log($"[ModelDownload] parentDir is null/empty");
                return;
            }

            AutomatonDebug.Log($"[ModelDownload] Extracting to: {parentDir}");

            // Extract asynchronously to not block
            await Task.Run(() => ZipFile.ExtractToDirectory(actualZipPath, parentDir, overwriteFiles: true));

            // Verify extraction by checking for model directory
            var modelDir = zipPath;
            if (Directory.Exists(modelDir))
            {
                var dllPath = Path.Combine(modelDir, "vosk.dll");
                if (File.Exists(dllPath))
                {
                    AutomatonDebug.Log($"[ModelDownload] Extraction verified: vosk.dll found at {dllPath}");
                }
                else
                {
                    AutomatonDebug.Log($"[ModelDownload] WARNING: vosk.dll NOT found at {dllPath}");
                }
            }
            else
            {
                AutomatonDebug.Log($"[ModelDownload] WARNING: Model directory not found after extraction: {modelDir}");
            }

            // Delete the zip file after successful extraction
            File.Delete(actualZipPath);
            AutomatonDebug.Log($"[ModelDownload] Extracted and cleaned up zip: {actualZipPath}");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[ModelDownload] Failed to extract zip: {ex}");
        }
    }

    private static async Task MoveFileWithRetryAsync(string sourcePath, string destPath, int maxRetries = 5, int retryDelayMs = 1000)
    {
        for (int attempt = 0; attempt < maxRetries; attempt++)
        {
            try
            {
                // Force garbage collection to release any file handles
                GC.Collect();
                GC.WaitForPendingFinalizers();
                
                // Also wait a bit to let OS release handles
                await Task.Delay(100);

                // Delete destination if exists
                if (File.Exists(destPath))
                {
                    File.Delete(destPath);
                }

                // Move temp file to final location
                File.Move(sourcePath, destPath);
                return; // Success
            }
            catch (IOException ex) when (attempt < maxRetries - 1)
            {
                AutomatonDebug.LogError($"[ModelDownload] Move attempt {attempt + 1} failed, retrying in {retryDelayMs}ms: {ex.Message}");
                await Task.Delay(retryDelayMs);
                retryDelayMs *= 2; // Exponential backoff
            }
        }

        // Final attempt - let any exception propagate with more info
        if (File.Exists(destPath))
        {
            try { File.Delete(destPath); } catch (Exception ex) { AutomatonDebug.LogError("Exception in MoveFileWithRetryAsync(): " + ex.Message + ex.InnerException + ex.StackTrace); }
        }
        File.Move(sourcePath, destPath);
    }
}
