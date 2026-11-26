using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace RightToolbox.Worker;

public static class TlsCertificates
{
    public static X509Certificate2 Create(CertificateRequest request)
    {
        using var temporary = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        var pfx = temporary.Export(X509ContentType.Pfx);
        try
        {
            // Schannel rejects ephemeral private keys. Import a disposable user key, not a trusted CA.
            return X509CertificateLoader.LoadPkcs12(pfx, null, OperatingSystem.IsWindows()
                ? X509KeyStorageFlags.UserKeySet : X509KeyStorageFlags.EphemeralKeySet);
        }
        finally { CryptographicOperations.ZeroMemory(pfx); }
    }
}
