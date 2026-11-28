using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace PersonaBot;

/// <summary>
/// Which language PersonaBot should start in on Windows when Settings says "Same as this device".
/// Run from a folder, that is Windows' display language, which .NET reports as the UI culture. Installed from the
/// Store it is not so simple: Windows works out a packaged app's language by matching the person's languages against
/// the ones the package's manifest declares, and reports en-US when the manifest lists too few. So a packaged
/// PersonaBot reads the person's language list itself and takes the first one it is translated into.
/// </summary>
internal static class WindowsLanguages
{
    private const int AppModelErrorNoPackage = 15700;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetCurrentPackageFamilyName(ref uint length, [Out] StringBuilder? packageFamilyName);

    /// <summary>Whether this process runs with a package identity (the Store install).</summary>
    public static bool IsPackaged
    {
        get
        {
            try
            {
                uint length = 0;
                return GetCurrentPackageFamilyName(ref length, null) != AppModelErrorNoPackage;
            }
            catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
            {
                Trace.WriteLine($"WindowsLanguages.IsPackaged: no package API on this Windows ({ex.GetType().Name}); treating as unpackaged");
                return false;
            }
        }
    }

    /// <summary>
    /// The person's languages in their order of preference (Windows Settings → Time &amp; language → Language &amp; region),
    /// as language tags such as "fr-FR". Empty when Windows doesn't say.
    /// </summary>
    public static IReadOnlyList<string> PreferredLanguages()
    {
        try
        {
            using var profile = Registry.CurrentUser.OpenSubKey(@"Control Panel\International\User Profile");
            if (profile?.GetValue("Languages") is string[] languages)
            {
                return languages.Where(l => !string.IsNullOrWhiteSpace(l)).ToArray();
            }
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            Trace.TraceWarning($"WindowsLanguages.PreferredLanguages: the language list could not be read: {ex.Message}");
        }
        return [];
    }

    /// <summary>
    /// The first of <paramref name="preferred"/> that PersonaBot is translated into (a regional form counts: fr-CA is
    /// French), or null when there is none.
    /// </summary>
    public static string? FirstTranslated(IReadOnlyList<string> preferred)
    {
        ArgumentNullException.ThrowIfNull(preferred);
        foreach (var tag in preferred)
        {
            CultureInfo culture;
            try
            {
                culture = CultureInfo.GetCultureInfo(tag);
            }
            catch (CultureNotFoundException)
            {
                continue;
            }
            for (var parent = culture; !string.IsNullOrEmpty(parent.Name); parent = parent.Parent)
            {
                if (Loc.Translations.Any(t => t.Id == parent.Name)) return tag;
            }
        }
        return null;
    }

    /// <summary>Tells Loc the device's language where .NET's own answer can't be relied on (see the class summary).</summary>
    public static void Apply()
    {
        var packaged = IsPackaged;
        Trace.WriteLine($"WindowsLanguages.Apply enter: packaged={packaged}, UI culture '{CultureInfo.CurrentUICulture.Name}'");
        if (!packaged)
        {
            Trace.WriteLine("WindowsLanguages.Apply exit: not packaged, Windows' display language is used");
            return;
        }
        var preferred = PreferredLanguages();
        var chosen = FirstTranslated(preferred);
        if (chosen == null)
        {
            Trace.WriteLine($"WindowsLanguages.Apply exit: none of [{string.Join(", ", preferred)}] is translated; the UI culture stands");
            return;
        }
        Loc.SetSystemLanguage(chosen);
        Trace.WriteLine($"WindowsLanguages.Apply exit: '{chosen}', the first translated language of [{string.Join(", ", preferred)}]");
    }
}
