using System.Buffers.Binary;
using PersonaBot;
using Xunit;

[Collection(SessionCollection.Name)]
public sealed class MachineResourceTests
{
    [Fact]
    public void ResourcesAreIsolatedPerVmAndDiskCannotShrink()
    {
        var folder = Path.Combine(Path.GetTempPath(), "personabot-resource-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var machine = new Machine { Id = Guid.NewGuid().ToString("N"), Name = "Resources test", Distribution = "ubuntu-24.04", Architecture = "x86_64", Folder = folder };
            var header = new byte[32];
            BinaryPrimitives.WriteUInt32BigEndian(header, 0x514649fb);
            BinaryPrimitives.WriteUInt64BigEndian(header.AsSpan(24), 16UL * 1024 * 1024 * 1024);
            File.WriteAllBytes(MachineResources.DiskPath(machine), header);
            Assert.Equal(16L * 1024 * 1024 * 1024, MachineResources.VirtualDiskBytes(machine));
            Assert.Throws<ArgumentException>(() => new MachineResources(4096, 8).Save(machine));
            new MachineResources(6144, 24).Save(machine);
            var settings = new Settings { MemoryMb = 2048, DiskGb = 32 };
            var configured = settings.ForMachine(machine);
            Assert.Equal(6144, configured.MemoryMb); Assert.Equal(24, configured.DiskGb);
            Assert.Equal(2048, settings.MemoryMb); Assert.Equal(32, settings.DiskGb);
            var other = new Machine { Id = Guid.NewGuid().ToString("N"), Name = "Other VM", Distribution = "debian-13", Architecture = "x86_64", Folder = folder };
            Assert.Equal(2048, settings.ForMachine(other).MemoryMb);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }
}
