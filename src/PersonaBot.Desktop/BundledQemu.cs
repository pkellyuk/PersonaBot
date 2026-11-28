namespace PersonaBot;

/// <summary>The custom runtime shipped beside the Windows app; never searches PATH or Program Files.</summary>
internal static class BundledQemu
{
    internal static string DirectoryPath => Path.Combine(AppContext.BaseDirectory, "qemu");
    internal static string ExecutablePath => Path.Combine(DirectoryPath, "qemu-system-x86_64.exe");

    internal static void Validate()
    {
        System.Diagnostics.Trace.WriteLine($"BundledQemu.Validate enter: {DirectoryPath}");
        foreach (var name in new[] { "qemu-system-x86_64.exe", "qemu-system-aarch64.exe", "qemu-img.exe", "personabot-build.json",
            "libEGL.dll", "libGLESv2.dll", "libepoxy-0.dll", "libvirglrenderer-1.dll", "libslirp-0.dll",
            "share/bios-256k.bin", "share/edk2-aarch64-code.fd", "share/edk2-aarch64-vars.fd" })
            if (!File.Exists(Path.Combine(DirectoryPath, name)))
            {
                System.Diagnostics.Trace.TraceError($"BundledQemu.Validate: {name} is missing from {DirectoryPath}");
                throw new FileNotFoundException(Loc.Text("PersonaBot's bundled QEMU runtime is incomplete. Restore the complete app folder."), name);
            }
        System.Diagnostics.Trace.WriteLine("BundledQemu.Validate exit: complete");
    }
}
