using System.IO;
using System.Text.Json;

// Replyable: telefondaki bildirimin yanıt kutusu var, bilgisayardan yanıt yazılabilir.
record NotificationEntry(string App, string Title, string Text, DateTime Time, string Key = "", bool Replyable = false);

// Bildirim geçmişi. Program kapanıp açılınca kaybolmasın diye dosyada tutulur.
// Kaynak ekranda duran bildirimleri yeniden yollayabilir; aynısı ikinci kez yazılmaz.
sealed class NotificationHistory
{
    const int MaxEntries = 500;

    // Uygulamalar aynı bildirimi art arda güncelleyebiliyor; bunlar tek kayıt sayılır.
    static readonly TimeSpan RepeatWindow = TimeSpan.FromSeconds(3);

    readonly Lock _gate = new();
    readonly string _path;
    readonly List<NotificationEntry> _items;
    int _version;

    public NotificationHistory(string fileName)
    {
        _path = Path.Combine(AppSettings.DataDirectory, fileName);
        _items = Load();
    }

    // Arayüz listeyi sadece bu sayı değişince yeniler.
    public int Version
    {
        get
        {
            lock (_gate)
                return _version;
        }
    }

    // En yenisi başta.
    public List<NotificationEntry> Items
    {
        get
        {
            lock (_gate)
                return [.. _items];
        }
    }

    // Yeni bir bildirimse ekler ve true döndürür.
    public bool Add(NotificationEntry notification)
    {
        lock (_gate)
        {
            if (_items.Any(item => IsSame(item, notification)))
                return false;

            var index = _items.FindIndex(item => item.Time <= notification.Time);
            _items.Insert(index < 0 ? _items.Count : index, notification);
            if (_items.Count > MaxEntries)
                _items.RemoveAt(_items.Count - 1);

            _version++;
            Save();
            return true;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _items.Clear();
            _version++;
            try
            {
                File.Delete(_path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                ErrorLog.Write(e);
            }
        }
    }

    static bool IsSame(NotificationEntry a, NotificationEntry b)
    {
        if (a.Key.Length == 0 || a.Key != b.Key)
            return false;
        if (a.Time == b.Time)
            return true;
        return a.Title == b.Title && a.Text == b.Text && (a.Time - b.Time).Duration() < RepeatWindow;
    }

    List<NotificationEntry> Load()
    {
        try
        {
            return JsonSerializer.Deserialize<List<NotificationEntry>>(File.ReadAllText(_path)) ?? [];
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    void Save()
    {
        try
        {
            // Yazarken kapanırsa eski geçmiş bozulmasın.
            Directory.CreateDirectory(AppSettings.DataDirectory);
            var partial = _path + ".yeni";
            File.WriteAllText(partial, JsonSerializer.Serialize(_items));
            File.Move(partial, _path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            ErrorLog.Write(e);
        }
    }
}
