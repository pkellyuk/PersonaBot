using System.Threading.Tasks;
using Automaton.Core.Services;

namespace Automaton.Desktop.Services;

public sealed class DesktopMasterCertificateService : IMasterCertificateService
{
    private readonly CertificateService _certificateService;

    public DesktopMasterCertificateService(CertificateService certificateService)
    {
        _certificateService = certificateService;
    }

    public Task<MasterCertificateResult> GenerateAsync()
    {
        var certificate = _certificateService.Generate();
        return Task.FromResult(new MasterCertificateResult
        {
            Thumbprint = certificate.Thumbprint ?? string.Empty,
            CertificatePath = _certificateService.GetCertificatePath()
        });
    }
}
