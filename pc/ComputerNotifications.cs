using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text.Json;
using Windows.UI.Notifications;
using Windows.UI.Notifications.Management;

// Windows'a gelen bildirimleri okur, geçmişe yazar ve telefona iletir.
// İzin kapalıyken Windows'tan hiçbir şey okunmaz, telefona da gönderilmez.
sealed class ComputerNotifications(Permissions permissions, CompanionHub companion) : IDisposable
{
    const string DisabledMessage = "Bilgisayardaki programın Ayarlar bölümünde \"Bilgisayar bildirimlerini telefona gönder\" seçeneğini açın.";

    // Windows bildirim geldiğini paketlenmemiş programlara haber vermiyor; bu yüzden aralıkla bakılır.
    static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);

    // Listede eskiden beri duran bildirimler telefonda uyarı çıkarmasın, sadece geçmişe girsin.
    static readonly TimeSpan FreshFor = TimeSpan.FromMinutes(1);

    static readonly TimeSpan OwnHintMemory = TimeSpan.FromMinutes(30);
    static readonly DateTime ProgramStart = DateTime.Now;
    static readonly ConcurrentDictionary<string, DateTime> OwnHints = new();

    // Program yeniden açılınca sayaç başa döner; telefon eski sürümü yeni sanmasın.
    readonly string _session = Guid.NewGuid().ToString("N")[..8];
    readonly CancellationTokenSource _stop = new();

    public NotificationHistory History { get; } = new("bilgisayar-bildirimleri.json");

    // Pencere olmadan çalışan deneme sunucusu kullanıcının gerçek bildirimlerini okumaz.
    public bool ReadWindows { get; set; } = true;

    public void Start() => _ = Task.Run(RunAsync);

    public void Dispose() => _stop.Cancel();

    // Tepsi uyarıları da Windows bildirimi olarak görünür ama Windows hangi programdan geldiğini söylemez.
    // İçeriği not edilir ki telefondan gelen bildirim telefona geri gitmesin.
    public static void NoteOwnHint(string title, string text)
    {
        var now = DateTime.Now;
        foreach (var (key, time) in OwnHints)
        {
            if (now - time > OwnHintMemory)
                OwnHints.TryRemove(key, out _);
        }
        OwnHints[HintKey(title, text)] = now;
    }

    static string HintKey(string title, string text) => $"{title.Trim()}\n{text.Trim()}";

    // Windows gerekiyorsa kullanıcıya sorar. Pencere iş parçacığından çağrılmalı.
    public static async Task<bool> RequestAccessAsync()
    {
        try
        {
            return await UserNotificationListener.Current.RequestAccessAsync() == UserNotificationListenerAccessStatus.Allowed;
        }
        catch (COMException e)
        {
            ErrorLog.Write(e);
            return false;
        }
    }

    // Telefon son gördüğü sürümü yollar; değişiklik yoksa liste tekrar gönderilmez.
    public string ReplyJson(string knownVersion)
    {
        if (!permissions.ShareComputerNotifications)
            return JsonSerializer.Serialize(new { ok = true, enabled = false, message = DisabledMessage });

        var version = $"{_session}-{History.Version}";
        return knownVersion == version
            ? JsonSerializer.Serialize(new { ok = true, enabled = true, version })
            : JsonSerializer.Serialize(new { ok = true, enabled = true, version, items = History.Items.Select(ForPhone) });
    }

    static object ForPhone(NotificationEntry entry) => new
    {
        app = entry.App,
        title = entry.Title,
        text = entry.Text,
        time = new DateTimeOffset(entry.Time).ToUnixTimeMilliseconds(),
        key = entry.Key,
    };

    async Task RunAsync()
    {
        using var timer = new PeriodicTimer(PollInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(_stop.Token))
            {
                if (ReadWindows && permissions.ShareComputerNotifications)
                    await ReadOnceAsync();
            }
        }
        catch (OperationCanceledException)
        {
            // Program kapanıyor.
        }
    }

    async Task ReadOnceAsync()
    {
        try
        {
            var listener = UserNotificationListener.Current;
            if (listener.GetAccessStatus() != UserNotificationListenerAccessStatus.Allowed)
                return;

            foreach (var item in await listener.GetNotificationsAsync(NotificationKinds.Toast))
            {
                if (Read(item) is not { } entry || !History.Add(entry))
                    continue;
                if (DateTime.Now - entry.Time < FreshFor)
                    await companion.PushComputerNotificationAsync(JsonSerializer.Serialize(ForPhone(entry)));
            }
        }
        catch (Exception e)
        {
            // Bu döngü arka planda çalışır: hata çıkarsa bir sonraki turda yeniden denenir, kesilmemeli.
            ErrorLog.Write(e);
        }
    }

    static NotificationEntry? Read(UserNotification item)
    {
        var app = AppName(item);
        if (app != null && (app.StartsWith("Köprü", StringComparison.OrdinalIgnoreCase) || app.StartsWith("Kopru", StringComparison.OrdinalIgnoreCase)))
            return null;

        var created = item.CreationTime.LocalDateTime;
        // Adı olmayanlar tepsi uyarısıdır. Program açılmadan önce kalanlar kendi eski uyarılarımız olabilir, ayırt edilemez.
        if (app == null && created < ProgramStart)
            return null;

        var binding = item.Notification.Visual?.GetBinding(KnownNotificationBindings.ToastGeneric);
        var lines = binding?.GetTextElements()
            .Select(element => element.Text)
            .Where(text => !string.IsNullOrWhiteSpace(text))
            .ToList();
        if (lines is not { Count: > 0 })
            return null;

        var text = string.Join("\n", lines.Skip(1));
        if (OwnHints.ContainsKey(HintKey(lines[0], text)))
            return null;

        return new NotificationEntry(app ?? "Windows", lines[0], text, created, item.Id.ToString());
    }

    // Bazı masaüstü programlarında Windows adı veremiyor, farklı hatalar da fırlatabiliyor.
    // Adın okunamaması bildirimi kaybettirmesin.
    static string? AppName(UserNotification item)
    {
        try
        {
            return item.AppInfo?.DisplayInfo?.DisplayName;
        }
        catch (Exception e) when (e is COMException or NotImplementedException or InvalidOperationException)
        {
            return null;
        }
    }
}
