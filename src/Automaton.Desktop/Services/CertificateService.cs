using System;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Automaton.Core.Services;

namespace Automaton.Desktop.Services;

public sealed class CertificateService
{
    private const string CertificateFileName = "master-cert.pfx";

    public string GetCertificatePath()
    {
        return Path.Combine(AutomatonPaths.HomeDirectory, CertificateFileName);
    }

    public X509Certificate2 LoadOrCreate()
    {
        var path = GetCertificatePath();
        if (File.Exists(path))
        {
            return X509CertificateLoader.LoadPkcs12FromFile(path, string.Empty, X509KeyStorageFlags.Exportable | X509KeyStorageFlags.MachineKeySet);
        }

        return Generate();
    }

    public X509Certificate2 Generate()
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
        request.CertificateExtensions.Add(sanBuilder.Build());

        var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(5));
        var exported = certificate.Export(X509ContentType.Pfx, string.Empty);
        File.WriteAllBytes(path, exported);
        return X509CertificateLoader.LoadPkcs12(exported, string.Empty, X509KeyStorageFlags.Exportable | X509KeyStorageFlags.MachineKeySet);
    }
}
