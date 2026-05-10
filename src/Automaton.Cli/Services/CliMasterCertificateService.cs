using System;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using Automaton.Core.Services;

namespace Automaton.Cli.Services;

public sealed class CliMasterCertificateService : IMasterCertificateService
{
    private const string CertificateFileName = "master-cert.pfx";

    public string GetCertificatePath()
    {
        return Path.Combine(AutomatonPaths.HomeDirectory, CertificateFileName);
    }

    public Task<MasterCertificateResult> GenerateAsync()
    {
        var certificate = LoadOrCreate();
        return Task.FromResult(new MasterCertificateResult
        {
            Thumbprint = certificate.Thumbprint ?? string.Empty,
            CertificatePath = GetCertificatePath()
        });
    }

    private X509Certificate2 LoadOrCreate()
    {
        var path = GetCertificatePath();
        if (File.Exists(path))
        {
            try
            {
                return X509CertificateLoader.LoadPkcs12FromFile(
                    path,
                    string.Empty,
                    X509KeyStorageFlags.Exportable | X509KeyStorageFlags.MachineKeySet);
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogWarning($"[CliMasterCertificateService] Failed to load existing certificate: {ex.Message}");
            }
        }

        return Generate();
    }

    private X509Certificate2 Generate()
    {
        var path = GetCertificatePath();
        Directory.CreateDirectory(AutomatonPaths.HomeDirectory);
        
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            $"CN={Environment.MachineName}",
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);

        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, false));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));

        var sanBuilder = new SubjectAlternativeNameBuilder();
        sanBuilder.AddDnsName("localhost");
        sanBuilder.AddDnsName(Environment.MachineName);
        sanBuilder.AddIpAddress(System.Net.IPAddress.Loopback);
        
        try
        {
            var hostEntry = System.Net.Dns.GetHostEntry(System.Net.Dns.GetHostName());
            foreach (var ip in hostEntry.AddressList)
            {
                if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                {
                    sanBuilder.AddIpAddress(ip);
                }
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"[CliMasterCertificateService] Could not add host IPs to certificate: {ex.Message}");
        }
        
        request.CertificateExtensions.Add(sanBuilder.Build());

        var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(5));
        var exported = certificate.Export(X509ContentType.Pfx, string.Empty);
        File.WriteAllBytes(path, exported);
        
        AutomatonDebug.Log($"[CliMasterCertificateService] Generated new certificate at {path}");
        
        return X509CertificateLoader.LoadPkcs12(
            exported,
            string.Empty,
            X509KeyStorageFlags.Exportable | X509KeyStorageFlags.MachineKeySet);
    }
}
