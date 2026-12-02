using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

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

    public static string NewToken() => RandomNumberGenerator.GetHexString(32, lowercase: true);

    // Anahtar tam 32 küçük onaltılık karakterdir. Telefonunki ve bilgisayarlara verilenler aynı biçimde.
    public static bool IsToken(string? text) =>
        text is { Length: 32 } && text.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f');

    // Dosyadaki anahtar bozuksa (yarım yazılmış, elle değiştirilmiş) yenisi üretilir; telefon yeniden eşleşir.
    public static string LoadOrCreateToken(string directory, string name = "anahtar.txt")
    {
        var path = Path.Combine(directory, name);
        try
        {
            if (File.Exists(path) && File.ReadAllText(path).Trim() is var saved && IsToken(saved))
                return saved;
        }
        catch (IOException)
        {
            // Okunamadıysa yenisi yazılır.
        }

        var token = NewToken();
        SaveToken(path, token);
        return token;
    }

    // Yazarken program kapanırsa eski anahtar bozulmasın: önce yanına yazılır, sonra yerine taşınır.
    public static void SaveToken(string path, string token)
    {
        var partial = path + ".yeni";
        File.WriteAllText(partial, token);
        File.Move(partial, path, overwrite: true);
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

// Kod okutmadan eşleşmenin ortak hesapları (bkz. docs/eslesme.md). Telefon ve Köprü TV de aynısını hesaplar.
static class PairCode
{
    const int MaxNameLength = 40;
    const string Nameless = "Adsız cihaz";

    // 16 rastgele bayt, URL'ye uygun Base64, dolgusuz: 22 karakter.
    public static string NewNonce() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    // Rastgele değer ve parmak izi aynı biçimde: 16-64 karakter, sadece harf, rakam, - ve _.
    public static bool IsNonce(string? text) =>
        text is { Length: >= 16 and <= 64 } && text.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    public static bool IsFingerprint(string? text) => IsNonce(text);

    // Taahhüt: rastgele değerin SHA-256 özeti, küçük harf onaltılık (64 karakter).
    public static string Commit(string nonce) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(nonce)));

    public static bool IsCommit(string? text) =>
        text is { Length: 64 } && text.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f');

    // İstemcinin en son açtığı değer, başta yolladığı taahhütle tutuyor mu.
    public static bool Opens(string commit, string nonce) =>
        IsNonce(nonce) && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Commit(nonce)), Encoding.ASCII.GetBytes(commit));

    // İki ekranda da görünen altı haneli sayı: sunucunun ve (bilgisayarlar arasında) isteyenin parmak izinden, iki
    // tarafın rastgele değerinden hesaplanır. Telefon ve Köprü TV'ye istek gönderen için clientFingerprint boş dizedir.
    public static string Number(string serverFingerprint, string clientFingerprint, string clientNonce, string serverNonce)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{serverFingerprint}|{clientFingerprint}|{clientNonce}|{serverNonce}"));
        var number = BinaryPrimitives.ReadUInt32LittleEndian(hash) % 1_000_000;
        return $"{number / 1000:000} {number % 1000:000}";
    }

    // Ağdan gelen ad ekranda gösterilmeden önce: görünmeyen ve yazının yönünü çeviren karakterler (Unicode Cc, Cf, Zl,
    // Zp) atılır, boşluklar teke iner, en çok 40 karakter kalır. Böylece bir cihaz adıyla onay penceresindeki yazıyı
    // bozamaz ya da başka bir cihaz gibi görünmek için görünmez karakter ekleyemez.
    public static string CleanName(string? name)
    {
        var clean = new StringBuilder();
        var count = 0;
        var space = false;
        foreach (var rune in (name ?? "").EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                continue;
            if (Rune.IsWhiteSpace(rune))
            {
                space = count > 0;
                continue;
            }
            if (count + (space ? 2 : 1) > MaxNameLength)
                break;
            if (space)
            {
                clean.Append(' ');
                count++;
                space = false;
            }
            clean.Append(rune.ToString());
            count++;
        }
        return count == 0 ? Nameless : clean.ToString();
    }

    // Kod okutmadan eşleşme sadece ev ağından istenebilir: özel ağ (10/8, 172.16/12, 192.168/16), bağlantı-yerel
    // (169.254/16, fe80::/10) ya da fc00::/7. Geri döngü (USB ve internet tüneli oradan gelir) ve diğerleri reddedilir.
    public static bool IsHomeNetwork(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address))
            return false;
        var bytes = address.GetAddressBytes();
        return address.AddressFamily switch
        {
            AddressFamily.InterNetwork =>
                bytes[0] == 10 || bytes[0] == 172 && bytes[1] is >= 16 and <= 31 || bytes[0] == 192 && bytes[1] == 168
                || bytes[0] == 169 && bytes[1] == 254,
            AddressFamily.InterNetworkV6 => address.IsIPv6LinkLocal || (bytes[0] & 0xFE) == 0xFC,
            _ => false,
        };
    }
}

// Kod okutmadan eşleşme isteklerinin sırası (telefon ve bilgisayar istekleri birlikte): aynı anda tek istek beklenir,
// reddedilen adres 60 saniye yeni istek gönderemez, bir istek cevaplanınca 3 saniye hiçbir istek kabul edilmez.
// Böylece ağdaki bir cihaz bu bilgisayarda art arda onay penceresi açtıramaz.
sealed class PairGate
{
    const long RejectedWaitMs = 60_000;
    const long AnsweredWaitMs = 3_000;

    readonly Lock _gate = new();
    readonly Dictionary<IPAddress, long> _rejected = [];
    bool _busy;
    long _quietUntil;

    // İstek beklemeye alınabiliyorsa null, alınamıyorsa isteyene gösterilecek neden döner.
    public string? Enter(IPAddress from)
    {
        from = Normalized(from);
        var now = Environment.TickCount64;
        lock (_gate)
        {
            foreach (var old in _rejected.Where(entry => entry.Value <= now).Select(entry => entry.Key).ToList())
                _rejected.Remove(old);
            if (_rejected.ContainsKey(from))
                return "İstek az önce reddedildi. Bir dakika sonra yeniden deneyin.";
            if (_busy || now < _quietUntil)
                return "Bilgisayar başka bir isteği bekliyor. Biraz sonra yeniden deneyin.";
            _busy = true;
            return null;
        }
    }

    // asked: kullanıcıya soruldu (cevaplandı, süresi doldu ya da isteyen vazgeçti). rejected: reddedildi ya da süresi doldu.
    public void Leave(IPAddress from, bool asked, bool rejected)
    {
        from = Normalized(from);
        var now = Environment.TickCount64;
        lock (_gate)
        {
            _busy = false;
            if (asked)
                _quietUntil = now + AnsweredWaitMs;
            if (rejected)
                _rejected[from] = now + RejectedWaitMs;
        }
    }

    static IPAddress Normalized(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
}
