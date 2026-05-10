using System;
using System.IO;
using System.Runtime.InteropServices;

namespace Automaton.Core.Services;

/// <summary>
/// Utility class for OS detection and OS-specific information.
/// </summary>
public static class OSUtility
{
    /// <summary>
    /// Gets OS-specific guidance for the assistant.
    /// </summary>
    /// <returns>String with OS-specific guidance.</returns>
    public static string GetOSGuidance()
    {
        AutomatonDebug.Log("OSUtility.GetOSGuidance: Entry");
        string result;
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            result = "You are running on Windows. Use Windows-style paths with backslashes (\\), " +
                   "e.g., C:\\Users\\username\\Documents. Be aware of Windows command syntax " +
                   "and environment variables like %USERPROFILE%.";
        }
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            result = "You are running on Linux. Use Unix-style paths with forward slashes (/), " +
                   "e.g., /home/username/Documents. Be aware of Linux command syntax " +
                   "and environment variables like $HOME.";
        }
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            result = "You are running on macOS. Use Unix-style paths with forward slashes (/), " +
                   "e.g., /Users/username/Documents. Be aware of macOS command syntax " +
                   "and environment variables like $HOME.";
        }
        else
        {
            result = "You are running on an unknown operating system. Use forward slashes (/) " +
                   "as path separators by default.";
        }
        AutomatonDebug.Log("OSUtility.GetOSGuidance: Exiting");
        return result;
    }

    /// <summary>
    /// Gets OS-specific path examples.
    /// </summary>
    /// <returns>String with OS-specific path examples.</returns>
    public static string GetOSPathExamples()
    {
        AutomatonDebug.Log("OSUtility.GetOSPathExamples: Entry");
        string result;
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            result = "Windows path examples:\n" +
                   "- User directory: C:\\Users\\username\\\n" +
                   "- Program Files: C:\\Program Files\\\n" +
                   "- System32: C:\\Windows\\System32\\\n" +
                   "- Use backslashes (\\) as path separators";
        }
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            result = "Linux path examples:\n" +
                   "- Home directory: /home/username/\n" +
                   "- Root: /\n" +
                   "- etc: /etc/\n" +
                   "- Use forward slashes (/) as path separators";
        }
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            result = "macOS path examples:\n" +
                   "- Home directory: /Users/username/\n" +
                   "- Applications: /Applications/\n" +
                   "- System: /System/\n" +
                   "- Use forward slashes (/) as path separators";
        }
        else
        {
            result = "Unknown OS - use forward slashes (/) as path separators";
        }
        AutomatonDebug.Log("OSUtility.GetOSPathExamples: Exiting");
        return result;
    }

    /// <summary>
    /// Gets detailed OS information.
    /// </summary>
    /// <returns>String with detailed OS information.</returns>
    public static string GetOSDetails()
    {
        AutomatonDebug.Log("OSUtility.GetOSDetails: Entry");
        string osDescription = RuntimeInformation.OSDescription;
        string osArchitecture = RuntimeInformation.OSArchitecture.ToString();
        string processArchitecture = RuntimeInformation.ProcessArchitecture.ToString();
        string frameworkDescription = RuntimeInformation.FrameworkDescription;
        char directorySeparator = Path.DirectorySeparatorChar;
        
        string homeDirectory;
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            homeDirectory = Environment.GetEnvironmentVariable("USERPROFILE") ??
                           Environment.GetEnvironmentVariable("HOMEDRIVE") + Environment.GetEnvironmentVariable("HOMEPATH");
        }
        else
        {
            homeDirectory = Environment.GetEnvironmentVariable("HOME") ?? "Unknown";
        }

        var result = $"- OS: {osDescription}\n" +
               $"- Architecture: {osArchitecture}\n" +
               $"- Process Architecture: {processArchitecture}\n" +
               $"- Framework: {frameworkDescription}\n" +
               $"- Path separator: '{directorySeparator}'\n" +
               $"- Home directory: {homeDirectory}";
        AutomatonDebug.Log("OSUtility.GetOSDetails: Exiting");
        return result;
    }

    /// <summary>
    /// Gets a complete OS information block for system prompts.
    /// </summary>
    /// <returns>String with complete OS information block.</returns>
    public static string GetOSInfoBlock()
    {
        AutomatonDebug.Log("OSUtility.GetOSInfoBlock: Entry");
        var result = $"OS-SPECIFIC GUIDANCE:\n" +
               $"{GetOSGuidance()}\n\n" +
               $"PATH EXAMPLES:\n" +
               $"{GetOSPathExamples()}\n\n" +
               $"CURRENT OS DETAILS:\n" +
               $"{GetOSDetails()}";
        AutomatonDebug.Log("OSUtility.GetOSInfoBlock: Exiting");
        return result;
    }
}