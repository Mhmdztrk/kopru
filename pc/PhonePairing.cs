using System.IO;
using System.Net;
using System.Text;

// Ağda bulunan telefon, kod okutmadan eşleşmek istiyor (TPH2, bkz. docs/eslesme.md). Sıra:
//   telefon "req <ad> <taahhüt>" → bilgisayar "nonce <rastgele>" → telefon "reveal <rastgele>" → bilgisayar taahhüdü
//   doğrular, iki ekranda da görünen sayıyla onay sorar → kabul edilirse "ok <eşleşme bağlantısı>" (QR'dakinin aynısı),
//   edilmezse "err <neden>".
// Telefon kendi rastgele değerini önce taahhüt eder, bilgisayarınkini gördükten sonra açar: arada kendini bilgisayar gibi
// gösteren bir cihaz iki tarafa da aynı sayıyı gösteremez. Sayı bu bilgisayarın parmak izini de içerir.
// Sadece ev ağından ve "ağda görünür ol" açıkken kabul edilir; istekler sıraya girer (bkz. PairGate).
sealed class PhonePairing(string fingerprint, Func<bool> visible, Func<string> pairingLink, PairGate gate)
{
    static readonly TimeSpan LineLimit = TimeSpan.FromSeconds(10);
    static readonly TimeSpan AskLimit = TimeSpan.FromMinutes(2);

    // Kullanıcıya sorar. Telefon vazgeçerse (bağlantıyı kaparsa) ya da 2 dakika geçerse dismissed iptal edilir, soru da
    // kapanmalı.
    public Func<PhonePairRequest, CancellationToken, Task<bool>>? Asked { get; set; }

    public async Task RunAsync(Stream stream, IPAddress from, CancellationToken cancel)
    {
        string? line;
        using (var first = CancellationTokenSource.CreateLinkedTokenSource(cancel))
        {
            first.CancelAfter(LineLimit);
            line = await LineReader.ReadAsync(stream, LineReader.SmallLimit * 2, first.Token);
        }
        if (line?.Split(' ') is not ["req", var encodedName, var commit]
            || LineReader.DecodeText(encodedName) is not { } rawName
            || !PairCode.IsCommit(commit))
            return;

        if (!visible())
        {
            await ReplyAsync(stream, "err " + Encoded("Bu bilgisayar ağda görünür değil. Bilgisayardaki Köprü'de Bağlantı bölümünden açılabilir."), cancel);
            return;
        }
        if (gate.Enter(from) is { } refusal)
        {
            await ReplyAsync(stream, "err " + Encoded(refusal), cancel);
            return;
        }

        var asked = false;
        var rejected = false;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            limit.CancelAfter(AskLimit + LineLimit * 2);

            var serverNonce = PairCode.NewNonce();
            await ReplyAsync(stream, "nonce " + serverNonce, limit.Token);
            using (var reveal = CancellationTokenSource.CreateLinkedTokenSource(limit.Token))
            {
                reveal.CancelAfter(LineLimit);
                line = await LineReader.ReadAsync(stream, LineReader.SmallLimit, reveal.Token);
            }
            if (line?.Split(' ') is not ["reveal", var clientNonce] || !PairCode.Opens(commit, clientNonce))
                return;

            // Telefon vazgeçince bağlantıyı kapatır: okuma biter, soru da kapanır.
            var gone = LineReader.ReadAsync(stream, LineReader.SmallLimit, limit.Token);
            using var dismissed = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
            dismissed.CancelAfter(AskLimit);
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

            var request = new PhonePairRequest(PairCode.CleanName(rawName), PairCode.Number(fingerprint, "", clientNonce, serverNonce), from.ToString());
            asked = true;
            var accepted = Asked is { } ask && await ask(request, dismissed.Token);
            if (gone.IsCompleted)
                return;
            rejected = !accepted;
            await ReplyAsync(stream, accepted ? "ok " + Encoded(pairingLink()) : "err " + Encoded("İstek bilgisayarda reddedildi ya da süresi doldu."), limit.Token);
        }
        finally
        {
            gate.Leave(from, asked, rejected);
        }
    }

    static string Encoded(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));

    static async Task ReplyAsync(Stream stream, string line, CancellationToken cancel)
    {
        await stream.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"), cancel);
        await stream.FlushAsync(cancel);
    }
}

// Code iki ekranda da görünen sayıdır, Address isteğin geldiği ağ adresi.
record PhonePairRequest(string Name, string Code, string Address);
