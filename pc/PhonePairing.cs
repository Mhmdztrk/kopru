using System.IO;
using System.Text;

// Ağda bulunan telefon, kod okutmadan eşleşmek istiyor. Sıra: telefon "req <ad> <rastgele>" yazar → bu bilgisayarda
// iki ekranda da görünen sayıyla onay sorulur → kabul edilirse "ok <eşleşme bağlantısı>" (kodla verilenin aynısı),
// edilmezse "err <neden>". Sayı bu bilgisayarın parmak izinden ve telefonun rastgele değerinden hesaplanır: arada
// kendini bilgisayar gibi gösteren bir cihaz olsa telefon onun parmak izini görür, sayılar tutmaz.
// Sadece ev ağından ve "ağda görünür ol" açıkken kabul edilir.
sealed class PhonePairing(string fingerprint, Func<bool> visible, Func<string> pairingLink)
{
    static readonly TimeSpan Limit = TimeSpan.FromMinutes(3);
    const int MaxNameLength = 80;

    int _asking;

    // Kullanıcıya sorar. Telefon vazgeçerse (bağlantıyı kaparsa) dismissed iptal edilir, soru da kapanır.
    public Func<PhonePairRequest, CancellationToken, Task<bool>>? Asked { get; set; }

    public async Task RunAsync(Stream stream, CancellationToken cancel)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(Limit);

        var line = await LineReader.ReadAsync(stream, LineReader.SmallLimit * 2, limit.Token);
        if (line?.Split(' ') is not ["req", var encodedName, var nonce]
            || LineReader.DecodeText(encodedName)?.Trim() is not { Length: > 0 and <= MaxNameLength } name
            || nonce.Length is < 16 or > 64 || !nonce.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            return;

        if (!visible())
        {
            await ReplyAsync(stream, "err " + Encoded("Bu bilgisayar ağda görünür değil. Bilgisayardaki Köprü'de Bağlantı bölümünden açılabilir."), limit.Token);
            return;
        }
        if (Interlocked.Exchange(ref _asking, 1) == 1)
        {
            await ReplyAsync(stream, "err " + Encoded("Bilgisayar başka bir isteği bekliyor. Biraz sonra yeniden deneyin."), limit.Token);
            return;
        }

        try
        {
            // Telefon vazgeçince bağlantıyı kapatır: okuma biter, soru da kapanır.
            var gone = LineReader.ReadAsync(stream, LineReader.SmallLimit, limit.Token);
            using var dismissed = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
            _ = gone.ContinueWith(task =>
            {
                _ = task.Exception;
                try
                {
                    dismissed.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // Soru çoktan bitti.
                }
            }, TaskScheduler.Default);

            var request = new PhonePairRequest(name, ComputerPeers.VerificationCode(fingerprint, nonce));
            var accepted = Asked is { } ask && await ask(request, dismissed.Token);
            if (gone.IsCompleted)
                return;
            await ReplyAsync(stream, accepted ? "ok " + Encoded(pairingLink()) : "err " + Encoded("İstek bilgisayarda reddedildi."), limit.Token);
        }
        finally
        {
            Interlocked.Exchange(ref _asking, 0);
        }
    }

    static string Encoded(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));

    static async Task ReplyAsync(Stream stream, string line, CancellationToken cancel)
    {
        await stream.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"), cancel);
        await stream.FlushAsync(cancel);
    }
}

// Code iki ekranda da görünen sayıdır.
record PhonePairRequest(string Name, string Code);
