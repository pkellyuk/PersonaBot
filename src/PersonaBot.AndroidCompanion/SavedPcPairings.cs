namespace PersonaBot;

/// <summary>A PC's pinned identity and its encrypted pairing and remote lookup credentials.</summary>
internal sealed record SavedPc(string Id, string? Name, string Device, string? Directory)
{
    public static string IdFor(string code) => Convert.ToHexString(ScreenPreviewProtocol.ParseCode(code).Fingerprint);
}

internal sealed record SavedPcPairings(SavedPc[] Pcs, string? ActiveId)
{
    internal SavedPc? Active => Pcs.FirstOrDefault(pc => pc.Id == ActiveId);

    internal SavedPcPairings SavePc(SavedPc pc, bool activate) => new(
        Pcs.Any(item => item.Id == pc.Id) ? Pcs.Select(item => item.Id == pc.Id ? pc : item).ToArray() : [.. Pcs, pc],
        activate ? pc.Id : ActiveId);

    internal static string ChatPreference(string pcId, string key) => $"pc.{pcId}.{key}";
}
