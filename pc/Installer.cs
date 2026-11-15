using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows;

// Başka bir yerden açılan Köprü exe'si kurulu Köprü'yü günceller: kullanıcı yeni sürümü indirip çift tıklayınca
// çalışan Köprü kapanır, bu dosya kurulu dosyanın yerine kopyalanır ve Köprü oradan yeniden açılır. Böylece
// Windows'u açılışta başlatan kayıt ve görev aynı yeri gösterir, eşleşmeler ve ayarlar kalır.
// Kurulu yer, Köprü'nün her açılışta yazdığı kayıttan okunur. Bu kayıttan önceki sürümlerde başlangıç kaydından
// ya da çalışan Köprü'nün kendisinden bulunur.
static class Installer
{
    public const string InstallOption = "--install-over";
    const string RecordName = "kurulum.txt";
    const string Title = "Köprü";
    const int ExitLimitMs = 15000;
    const int ReplaceAttempts = 40;
    const int RetryDelayMs = 250;

    static string RecordPath => Path.Combine(AppSettings.DataDirectory, RecordName);

    // Çalışan asıl kopya kendi yerini yazar.
    public static void Remember()
    {
        try
        {
            Directory.CreateDirectory(AppSettings.DataDirectory);
            File.WriteAllText(RecordPath, Environment.ProcessPath ?? "", Encoding.UTF8);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Kayıt yazılamazsa bir sonraki güncelleme yeri başlangıç kaydından bulur.
        }
    }

    // true: bu kopya güncellemeyle ilgilendi (yaptı, onay istedi ya da hata gösterdi), kendisi açılmamalı.
    public static bool Run(int port, string? installOver)
    {
        var self = Environment.ProcessPath;
        if (self == null)
            return false;

        // Yönetici onayıyla yeniden açılan kopya: sorulmuştu, doğrudan kurar.
        if (installOver != null)
        {
            Install(self, installOver, port);
            return true;
        }

        var installed = FindInstalled(self);
        if (installed == null || SamePath(installed, self) || !File.Exists(installed) || SameContent(installed, self))
            return false;

        var question = $"Köprü {Version(self)} kurulsun mu?\n\nKurulu Köprü: {installed}" +
            (NewerInstalled(installed, self) ? $"\nKurulu sürüm ({Version(installed)}) bundan daha yeni." : "") +
            "\n\nÇalışan Köprü kapanır, bu dosya onun yerine kopyalanır ve Köprü yeniden açılır. Eşleşmeler ve ayarlar kalır.";
        if (MessageBox.Show(question, Title, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return false;

        // Açılışta yönetici olarak başlatan görev varsa çalışan Köprü yöneticidir: onu kapatmak ve görevi
        // çalıştırmak için bu kopya da yönetici olmalı. Kurulu klasöre yazılamıyorsa da öyle.
        if (!Elevation.IsElevated && (StartupEntry.TaskExists() || !CanWrite(installed)))
        {
            try
            {
                using var elevated = Process.Start(new ProcessStartInfo(self, $"{InstallOption} \"{installed}\" --port {port}")
                {
                    UseShellExecute = true,
                    Verb = "runas",
                });
            }
            catch (Win32Exception)
            {
                MessageBox.Show("Windows onayı verilmediği için Köprü güncellenmedi.", Title, MessageBoxButton.OK, MessageBoxImage.Information);
            }
            return true;
        }

        Install(self, installed, port);
        return true;
    }

    static void Install(string self, string installed, int port)
    {
        try
        {
            StopRunning(installed, port);
            Replace(self, installed);
            Start(installed, port);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        {
            MessageBox.Show($"Köprü güncellenemedi: {e.Message}", Title, MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // Çalışan Köprü'ye kapanmasını söyler (eski sürümler de bu olayı dinler) ve tek kopya kilidi boşalana kadar
    // bekler. Kapanmazsa süreci sonlandırır.
    static void StopRunning(string installed, int port)
    {
        try
        {
            if (EventWaitHandle.TryOpenExisting($@"Local\Kopru-devret-{port}", out var handOver))
            {
                using (handOver)
                    handOver.Set();
            }
        }
        catch (UnauthorizedAccessException)
        {
            // Yönetici olarak çalışıyor; aşağıda süre dolunca sonlandırılmaya çalışılır.
        }

        bool free;
        using (var instance = new Mutex(false, $@"Local\Kopru-{port}"))
        {
            try
            {
                free = instance.WaitOne(ExitLimitMs);
            }
            catch (AbandonedMutexException)
            {
                free = true;
            }
            if (free)
                instance.ReleaseMutex();
        }

        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(installed)))
        {
            using (process)
            {
                if (process.Id == Environment.ProcessId || ImagePath(process) is not { } path || !SamePath(path, installed))
                    continue;
                // Kilit boşaldıysa süreç zaten kapanıyor: bitmesi beklenir.
                if (!free)
                    process.Kill();
                process.WaitForExit(ExitLimitMs);
            }
        }
    }

    // Önce yanına kopyalanır, sonra yerine taşınır: kopyalama yarıda kalırsa kurulu dosya bozulmaz.
    // Kapanan sürecin dosya kilidi biraz geç kalkabilir, taşıma birkaç kez denenir.
    static void Replace(string self, string installed)
    {
        var temporary = installed + ".yeni";
        File.Copy(self, temporary, overwrite: true);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(temporary, installed, overwrite: true);
                return;
            }
            catch (Exception e) when ((e is IOException or UnauthorizedAccessException) && attempt < ReplaceAttempts)
            {
                Thread.Sleep(RetryDelayMs);
            }
            catch
            {
                File.Delete(temporary);
                throw;
            }
        }
    }

    // Görev varsa onunla açılır (yönetici olarak, tepside), sonra pencere öne getirilir. Yoksa doğrudan açılır.
    static void Start(string installed, int port)
    {
        if (StartupEntry.TaskExists() && SamePath(StartupEntry.RegisteredPath() ?? "", installed) && StartupEntry.RunTask())
        {
            ShowWhenReady(port);
            return;
        }
        using var process = Process.Start(new ProcessStartInfo(installed) { UseShellExecute = true });
    }

    static void ShowWhenReady(int port)
    {
        for (var waited = 0; waited < ExitLimitMs; waited += RetryDelayMs)
        {
            try
            {
                if (EventWaitHandle.TryOpenExisting($@"Local\Kopru-goster-{port}", out var show))
                {
                    using (show)
                        show.Set();
                    return;
                }
            }
            catch (UnauthorizedAccessException)
            {
                return;
            }
            Thread.Sleep(RetryDelayMs);
        }
    }

    static string? FindInstalled(string self)
    {
        try
        {
            var recorded = File.ReadAllText(RecordPath).Trim();
            if (recorded.Length > 0 && File.Exists(recorded))
                return recorded;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Kayıt yok: eski sürüm.
        }

        if (StartupEntry.RegisteredPath() is { } registered && File.Exists(registered))
            return registered;

        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(self)))
        {
            using (process)
            {
                if (process.Id != Environment.ProcessId && ImagePath(process) is { } path)
                    return path;
            }
        }
        return null;
    }

    static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

    static bool SameContent(string a, string b)
    {
        try
        {
            if (new FileInfo(a).Length != new FileInfo(b).Length)
                return false;
            using var first = File.OpenRead(a);
            using var second = File.OpenRead(b);
            return SHA256.HashData(first).AsSpan().SequenceEqual(SHA256.HashData(second));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    static bool CanWrite(string installed)
    {
        var probe = Path.Combine(Path.GetDirectoryName(installed) ?? ".", $"kopru-yazma-{Environment.ProcessId}.tmp");
        try
        {
            File.WriteAllBytes(probe, []);
            File.Delete(probe);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    static Version? FileVersion(string path) =>
        System.Version.TryParse(FileVersionInfo.GetVersionInfo(path).FileVersion, out var version) ? version : null;

    static string Version(string path) => FileVersion(path) is { Major: >= 4 } version ? $"{version.Major}.{version.Minor}" : "(eski sürüm)";

    static bool NewerInstalled(string installed, string self) =>
        FileVersion(installed) is { Major: >= 4 } old && FileVersion(self) is { } current && old > current;

    // Yönetici olarak çalışan süreçte de çalışır: sadece sınırlı sorgu izni ister.
    static string? ImagePath(Process process)
    {
        const uint QueryLimited = 0x1000;
        var handle = OpenProcess(QueryLimited, false, process.Id);
        if (handle == IntPtr.Zero)
            return null;
        try
        {
            var size = 1024;
            var buffer = new StringBuilder(size);
            return QueryFullProcessImageName(handle, 0, buffer, ref size) ? buffer.ToString() : null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr OpenProcess(uint access, bool inherit, int processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder name, ref int size);

    [DllImport("kernel32.dll")]
    static extern bool CloseHandle(IntPtr handle);
}
