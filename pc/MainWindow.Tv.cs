using System.Net;
using System.Windows;
using System.Windows.Controls;

// Televizyon bölümü: eklenen Google TV'ler, ağda arama, adresle ekleme. Kumanda ayrı pencerede açılır (TvWindow).
sealed partial class MainWindow
{
    readonly Dictionary<string, TvWindow> _tvWindows = [];
    bool _findingTvs;

    void SetUpTv() => ShowTvs();

    void ShowTvs(string? select = null)
    {
        TvList.Items.Clear();
        foreach (var tv in _settings.Tvs)
        {
            var item = new ListBoxItem { Content = $"{tv.Name} ({tv.Host})", Tag = tv.Host };
            TvList.Items.Add(item);
            if (tv.Host == select)
                TvList.SelectedItem = item;
        }
        if (TvList.SelectedItem == null && TvList.Items.Count > 0)
            TvList.SelectedIndex = 0;
    }

    TvEntry? SelectedTv => TvList.SelectedItem is ListBoxItem { Tag: string host }
        ? _settings.Tvs.FirstOrDefault(tv => tv.Host == host)
        : null;

    void OnOpenTv(object sender, RoutedEventArgs e)
    {
        if (SelectedTv is not { } tv)
        {
            TvListResult.Text = _settings.Tvs.Count == 0 ? "Önce aşağıdan bir televizyon ekleyin." : "Bir televizyon seçin.";
            return;
        }
        TvListResult.Text = "";
        OpenTv(tv);
    }

    void OpenTv(TvEntry tv)
    {
        if (_tvWindows.TryGetValue(tv.Host, out var open))
        {
            if (open.WindowState == WindowState.Minimized)
                open.WindowState = WindowState.Normal;
            open.Activate();
            return;
        }
        var window = new TvWindow(tv, SaveTv);
        _tvWindows[tv.Host] = window;
        window.Closed += (_, _) => _tvWindows.Remove(tv.Host);
        window.Show();
    }

    // Televizyon penceresi Köprü TV ile eşleşince anahtarı buraya kaydettirir.
    void SaveTv(TvEntry updated)
    {
        var index = _settings.Tvs.FindIndex(tv => tv.Host == updated.Host);
        if (index < 0)
            return;
        _settings.Tvs[index] = updated;
        _settings.Save();
    }

    void OnRemoveTv(object sender, RoutedEventArgs e)
    {
        if (SelectedTv is not { } tv)
            return;
        if (_tvWindows.TryGetValue(tv.Host, out var open))
            open.Close();
        _settings.Tvs.RemoveAll(item => item.Host == tv.Host);
        _settings.Save();
        TvListResult.Text = $"{tv.Name} listeden kaldırıldı. Televizyon bu bilgisayarı eşleşmiş cihazlarında tutmaya devam eder.";
        ShowTvs();
    }

    async void OnFindTvs(object sender, RoutedEventArgs e)
    {
        if (_findingTvs)
            return;
        _findingTvs = true;
        TvFindButton.IsEnabled = false;
        TvAddResult.Text = "Aranıyor…";
        try
        {
            var found = await TvDiscovery.FindAsync(CancellationToken.None);
            TvFoundList.Items.Clear();
            foreach (var tv in found)
                TvFoundList.Items.Add(new ListBoxItem { Content = $"{tv.Name} ({tv.Host})", Tag = tv });
            var any = found.Count > 0;
            TvFoundList.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
            TvAddFoundButton.Visibility = TvFoundList.Visibility;
            if (any)
                TvFoundList.SelectedIndex = 0;
            TvAddResult.Text = any
                ? $"{found.Count} televizyon bulundu."
                : "Televizyon bulunamadı. Açık ve aynı ağda olduğundan emin olun ya da adresini yazın.";
        }
        catch (Exception error) when (error is System.Net.NetworkInformation.NetworkInformationException
            or System.Net.Sockets.SocketException or System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            ErrorLog.Write(error);
            TvAddResult.Text = "Ağda arama yapılamadı. Televizyonun adresini yazarak ekleyin.";
        }
        finally
        {
            _findingTvs = false;
            TvFindButton.IsEnabled = true;
        }
    }

    void OnAddFoundTv(object sender, RoutedEventArgs e)
    {
        if (TvFoundList.SelectedItem is ListBoxItem { Tag: TvFound found })
            AddTv(found.Name, found.Host);
    }

    void OnAddTvByAddress(object sender, RoutedEventArgs e)
    {
        var host = TvAddressBox.Text.Trim();
        if (!IPAddress.TryParse(host, out _) && Uri.CheckHostName(host) != UriHostNameType.Dns)
        {
            TvAddResult.Text = "Adres anlaşılmadı. 192.168.1.20 gibi yazın.";
            return;
        }
        TvAddressBox.Clear();
        AddTv($"Televizyon ({host})", host);
    }

    // Aynı adres zaten varsa adı güncellenir, eşleşme bilgileri korunur.
    void AddTv(string name, string host)
    {
        var index = _settings.Tvs.FindIndex(tv => tv.Host == host);
        if (index >= 0)
            _settings.Tvs[index] = _settings.Tvs[index] with { Name = name };
        else
            _settings.Tvs.Add(new TvEntry(name, host));
        _settings.Save();
        ShowTvs(host);
        TvAddResult.Text = $"{name} eklendi. Kumandayı yukarıdan açın.";
        OpenTv(_settings.Tvs.First(tv => tv.Host == host));
    }
}
