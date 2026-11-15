using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

// Telefonla eşleşme için gerekenler: ağ adresi, gizli anahtar ve sertifika.
static class Pairing
{
    // Sanal bağdaştırıcıları (Hyper-V, WSL) elemek için sadece ağ geçidi olan bağlantıya bakılır.
    public static IPAddress FindLanAddress() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up)
            .Select(n => n.GetIPProperties())
            .Where(p => p.GatewayAddresses.Any(g =>
                g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)))
            .SelectMany(p => p.UnicastAddresses)
            .Select(a => a.Address)
            .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
        ?? IPAddress.Loopback;

    public static string LoadOrCreateToken(string directory)
    {
        var path = Path.Combine(directory, "anahtar.txt");
        if (File.Exists(path))
            return File.ReadAllText(path).Trim();

        var token = RandomNumberGenerator.GetHexString(32, lowercase: true);
        File.WriteAllText(path, token);
        return token;
    }

    // Sertifikanın SHA-256 özetinin ilk 16 baytı. QR'a sığması için kısa tutuluyor, Android tarafıyla aynı olmalı.
    public static string Fingerprint(X509Certificate2 certificate) =>
        Convert.ToBase64String(SHA256.HashData(certificate.RawData).AsSpan(0, 16))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    // Sertifika bilgisayarın kimliğidir: telefon ve diğer bilgisayarlar onu parmak iziyle tanır, adresle değil.
    // Eskiden her ağ adresi için ayrı sertifika üretiliyordu; modem yeni adres verince bilgisayar yeni bir kimlik
    // alıyor, telefonda ve diğer bilgisayarda ikinci kez ekleniyordu. Artık adres değişse de aynısı kullanılır.
    // Eskilerden biri varsa (önce bugünkü adresinki, yoksa en son yazılanı) o kimlik devam eder.
    public static X509Certificate2 LoadOrCreateCertificate(string directory, IPAddress address)
    {
        var path = Path.Combine(directory, "sertifika.pfx");
        if (!File.Exists(path))
        {
            var current = Path.Combine(directory, $"sertifika-{address}.pfx");
            var previous = File.Exists(current)
                ? current
                : Directory.EnumerateFiles(directory, "sertifika-*.pfx").OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
            if (previous != null)
                File.Copy(previous, path);
        }
        // Süresi dolmuş olsa da kullanılır: telefon ve diğer bilgisayarlar süreye bakmıyor, yenisi kimliği değiştirirdi.
        if (File.Exists(path))
            return X509CertificateLoader.LoadPkcs12FromFile(path, null);

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=Kopru", key, HashAlgorithmName.SHA256);

        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(address);
        names.AddIpAddress(IPAddress.Loopback);
        names.AddDnsName("localhost");
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            [new Oid("1.3.6.1.5.5.7.3.1")], critical: false));

        var now = DateTimeOffset.Now;
        // Bağlananlar sertifikayı süresine değil parmak izine bakarak tanır; süre dolup yenisi üretilirse herkes yeniden
        // eşleşmek zorunda kalırdı. Bu yüzden uzun tutulur.
        using var created = request.CreateSelfSigned(now.AddDays(-1), now.AddYears(30));
        var pfx = created.Export(X509ContentType.Pfx);
        File.WriteAllBytes(path, pfx);
        return X509CertificateLoader.LoadPkcs12(pfx, null);
    }
}
