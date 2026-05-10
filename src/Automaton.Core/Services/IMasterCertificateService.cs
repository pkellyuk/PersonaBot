namespace Automaton.Core.Services;

public sealed class MasterCertificateResult
{
    public string Thumbprint { get; init; } = string.Empty;
    public string? CertificatePath { get; init; }
}

public interface IMasterCertificateService
{
    Task<MasterCertificateResult> GenerateAsync();
}
