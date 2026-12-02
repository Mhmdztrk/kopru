using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Windows.Interop;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

// Saatin yanındaki simge. Pencere kapalıyken programa buradan ulaşılır.
sealed class TrayIcon : IDisposable
{
    readonly Forms.NotifyIcon _icon;

    public TrayIcon(
        string title, Action open, Action toggleMute, Func<bool> isMuted, Action toggleRemote, Func<bool> isRemoteOpen, Action exit)
    {
        var mute = new Forms.ToolStripMenuItem("Sessize al");
        mute.Click += (_, _) => toggleMute();
        var remote = new Forms.ToolStripMenuItem("İnternete açık");
        remote.Click += (_, _) => toggleRemote();

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Pencereyi aç", null, (_, _) => open());
        menu.Items.Add(mute);
        menu.Items.Add(remote);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Çıkış", null, (_, _) => exit());
        menu.Opening += (_, _) =>
        {
            mute.Checked = isMuted();
            remote.Checked = isRemoteOpen();
        };

        using var iconFile = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/app.ico")).Stream;
        _icon = new Forms.NotifyIcon
        {
            Icon = new System.Drawing.Icon(iconFile, Forms.SystemInformation.SmallIconSize),
            Text = title,
            ContextMenuStrip = menu,
            Visible = true,
        };
        _icon.DoubleClick += (_, _) => open();
    }

    public void ShowHint(string title, string text)
    {
        ComputerNotifications.NoteOwnHint(title, text);
        _icon.ShowBalloonTip(4000, title, text, Forms.ToolTipIcon.None);
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
    }
}

// Mikrofon sessizdeyken ekranın köşesinde duran küçük uyarı. Tıklamaları ve odağı almaz.
sealed class MuteIndicator : System.Windows.Window
{
    const int ExtendedStyle = -20;
    const int ExTransparent = 0x20;
    const int ExToolWindow = 0x80;
    const int ExNoActivate = 0x08000000;
    const double EdgeGap = 24;

    public MuteIndicator()
    {
        WindowStyle = System.Windows.WindowStyle.None;
        ResizeMode = System.Windows.ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = System.Windows.Media.Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        SizeToContent = System.Windows.SizeToContent.WidthAndHeight;
        Title = "Mikrofon kapalı";
        Content = new System.Windows.Controls.Border
        {
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xC6, 0x2F, 0x1B)),
            CornerRadius = new System.Windows.CornerRadius(18),
            Padding = new System.Windows.Thickness(16, 8, 16, 8),
            Child = new System.Windows.Controls.TextBlock
            {
                Text = "Mikrofon kapalı",
                Foreground = System.Windows.Media.Brushes.White,
                FontWeight = System.Windows.FontWeights.SemiBold,
                FontSize = 14,
            },
        };

        SourceInitialized += (_, _) =>
        {
            var handle = new WindowInteropHelper(this).Handle;
            SetWindowLongPtr(handle, ExtendedStyle, GetWindowLongPtr(handle, ExtendedStyle) | ExTransparent | ExToolWindow | ExNoActivate);
        };
        SizeChanged += (_, _) =>
        {
            var area = System.Windows.SystemParameters.WorkArea;
            Left = area.Right - ActualWidth - EdgeGap;
            Top = area.Bottom - ActualHeight - EdgeGap;
        };
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    static extern nint GetWindowLongPtr(IntPtr window, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    static extern nint SetWindowLongPtr(IntPtr window, int index, nint value);
}

// Program kapalı ya da arka plandayken de çalışan klavye kısayolu.
sealed class GlobalHotkey : IDisposable
{
    const int HotkeyId = 1;
    const int WmHotkey = 0x0312;
    const uint ModAlt = 0x1;
    const uint ModControl = 0x2;
    const uint ModNoRepeat = 0x4000;
    const uint KeyM = 0x4D;

    public const string Name = "Ctrl+Alt+M";

    readonly IntPtr _window;
    readonly HwndSource? _source;
    readonly HwndSourceHook _hook;

    public GlobalHotkey(IntPtr window, Action pressed)
    {
        _window = window;
        _hook = (IntPtr _, int message, IntPtr wParam, IntPtr _, ref bool handled) =>
        {
            if (message == WmHotkey && wParam == HotkeyId)
            {
                pressed();
                handled = true;
            }
            return IntPtr.Zero;
        };

        IsRegistered = RegisterHotKey(window, HotkeyId, ModControl | ModAlt | ModNoRepeat, KeyM);
        if (IsRegistered)
        {
            _source = HwndSource.FromHwnd(window);
            _source?.AddHook(_hook);
        }
    }

    // Başka bir program aynı kısayolu aldıysa Windows izin vermez.
    public bool IsRegistered { get; }

    public void Dispose()
    {
        if (!IsRegistered)
            return;
        _source?.RemoveHook(_hook);
        UnregisterHotKey(_window, HotkeyId);
    }

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool UnregisterHotKey(IntPtr window, int id);
}

static class Elevation
{
    public static bool IsElevated { get; } =
        new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

    public const string GuardedMessage =
        "Köprü yönetici olarak çalışırken Windows ve Program Files klasörlerine dosya kaydedilmez, bu klasörler paylaşılmaz. " +
        "Kayıt ya da paylaşılan klasörü başka bir yere alın.";

    // Yönetici olarak çalışırken diğer cihazlardan gelen dosya Windows ve Program Files klasörlerine yazılmaz, bu
    // klasörler paylaşılmaz: yönetici yetkisiyle oraya konan bir dosya (ör. DLL) başka programların içinde çalışabilirdi.
    public static bool Guards(string path)
    {
        if (!IsElevated)
            return false;
        try
        {
            var full = Path.GetFullPath(path).TrimEnd('\\') + "\\";
            return new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            }.Any(root => root.Length > 0 && full.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return true;
        }
    }

    // Yönetici olmayan bir programın bu dosyayı ya da bulunduğu klasörü değiştirip değiştiremeyeceği: yöneticiler,
    // SYSTEM ve TrustedInstaller dışında birine yazma izni verilmişse evet. Kullanıcının kendi klasörleri (Masaüstü,
    // İndirilenler, AppData) böyledir: oradaki exe'yi yöneticisiz çalışan herhangi bir program değiştirebilir.
    public static bool OthersCanWrite(string file)
    {
        try
        {
            return HasForeignWrite(new FileInfo(file).GetAccessControl())
                || HasForeignWrite(new DirectoryInfo(Path.GetDirectoryName(file)!).GetAccessControl());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    static bool HasForeignWrite(FileSystemSecurity security)
    {
        const FileSystemRights Writes = FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.Delete
            | FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
        var trusted = new HashSet<SecurityIdentifier>
        {
            new(WellKnownSidType.BuiltinAdministratorsSid, null),
            new(WellKnownSidType.LocalSystemSid, null),
            new("S-1-5-80-956008885-3425610026-3337006585-1004541026-2017452271"),
        };
        foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType == AccessControlType.Allow && (rule.FileSystemRights & Writes) != 0
                && (rule.PropagationFlags & PropagationFlags.InheritOnly) == 0
                && rule.IdentityReference is SecurityIdentifier sid && !trusted.Contains(sid))
                return true;
        }
        return false;
    }
}

// Windows açılırken programı tepsi simgesi olarak başlatan kayıt. Sadece bu kullanıcıyı etkiler.
// Program yönetici olarak açıkken kayıt, oturum açılınca onay sormadan yönetici olarak başlatan zamanlanmış
// göreve dönüşür: Run kaydından açılan program hep yöneticisiz başlar, kullanıcının yönetici olarak açma
// seçimi kaybolurdu. Görevi kurmak ve silmek de yönetici ister.
static class StartupEntry
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string ValueName = "Kopru";
    const string OldValueName = "TelefonMikrofon";
    const string TaskName = "Kopru";

    // Sistem programları tam yoluyla çağrılır: çalışma klasörüne ya da PATH'e konmuş aynı adlı bir program çalışmasın.
    static readonly string Schtasks = Path.Combine(Environment.SystemDirectory, "schtasks.exe");

    static string Command => $"\"{Environment.ProcessPath}\" --tray";

    public static bool IsEnabled => RunValueExists || TaskExists();

    static bool RunValueExists
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(ValueName) != null;
        }
    }

    public static void SetEnabled(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled)
        {
            if (Elevation.IsElevated)
            {
                RegisterTask();
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            }
            // Görev varken Run kaydı da eklenirse oturum açılınca program iki kez başlardı.
            else if (!TaskExists())
            {
                key.SetValue(ValueName, Command);
            }
            return;
        }

        key.DeleteValue(ValueName, throwOnMissingValue: false);
        if (TaskExists())
            DeleteTask();
    }

    // Program başka klasöre taşındıysa kayıt eski yolu göstermesin, eski adla kalan kayıt da yeni ada geçsin.
    // Yönetici olarak açılınca Run kaydı göreve taşınır.
    public static void RefreshPath()
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        var runEnabled = key.GetValue(ValueName) != null || key.GetValue(OldValueName) != null;
        key.DeleteValue(OldValueName, throwOnMissingValue: false);

        if (Elevation.IsElevated && (runEnabled || TaskExists()))
        {
            RegisterTask();
            key.DeleteValue(ValueName, throwOnMissingValue: false);
        }
        else if (runEnabled)
        {
            key.SetValue(ValueName, Command);
        }
    }

    // Yöneticisiz programa görev okunmayabilir; erişim reddi de görevin var olduğunu gösterir.
    public static bool TaskExists()
    {
        const int NotFound = 1;
        return RunSchtasks($"/Query /TN \"{TaskName}\"") != NotFound;
    }

    // Görevi hemen çalıştırır: program görevdeki yerinden, görevin yetkisiyle ve tepside açılır.
    public static bool RunTask() => RunSchtasks($"/Run /TN \"{TaskName}\"") == 0;

    // Başlangıç kaydındaki exe: Run kaydı ya da görev. Yeni sürüm kurulu Köprü'yü bununla bulur.
    public static string? RegisteredPath()
    {
        using (var key = Registry.CurrentUser.OpenSubKey(RunKey))
        {
            if (key?.GetValue(ValueName) is string command && command.Split('"', StringSplitOptions.RemoveEmptyEntries) is [var quoted, ..])
                return quoted.Trim();
        }

        return TaskPath();
    }

    // Yönetici olarak başlatan görevin çalıştırdığı exe. Görev yoksa ya da okunamıyorsa null.
    public static string? TaskPath()
    {
        var xml = RunSchtasks($"/Query /TN \"{TaskName}\" /XML", out var output) == 0 ? output : "";
        var match = System.Text.RegularExpressions.Regex.Match(xml, "<Command>(.*?)</Command>");
        return match.Success ? System.Net.WebUtility.HtmlDecode(match.Groups[1].Value).Trim('"', ' ') : null;
    }

    // Görev oturum açan kullanıcı için, onun masaüstünde çalışır. Süre sınırı yoktur, pille durmaz.
    // Görevlerin varsayılan önceliği normalin altında: ses akışı takılmasın diye normal öncelik verilir.
    static void RegisterTask()
    {
        var user = SecurityElement.Escape(WindowsIdentity.GetCurrent().Name);
        var path = SecurityElement.Escape(Environment.ProcessPath!);
        var folder = SecurityElement.Escape(AppContext.BaseDirectory.TrimEnd('\\'));
        var xml = $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo>
                <Description>Köprü'yü oturum açılınca yönetici olarak saatin yanında başlatır.</Description>
              </RegistrationInfo>
              <Triggers>
                <LogonTrigger>
                  <Enabled>true</Enabled>
                  <UserId>{user}</UserId>
                </LogonTrigger>
              </Triggers>
              <Principals>
                <Principal id="Author">
                  <UserId>{user}</UserId>
                  <LogonType>InteractiveToken</LogonType>
                  <RunLevel>HighestAvailable</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <IdleSettings>
                  <StopOnIdleEnd>false</StopOnIdleEnd>
                  <RestartOnIdle>false</RestartOnIdle>
                </IdleSettings>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>4</Priority>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>{path}</Command>
                  <Arguments>--tray</Arguments>
                  <WorkingDirectory>{folder}</WorkingDirectory>
                </Exec>
              </Actions>
            </Task>
            """;

        // Görev dosyası %TEMP%'e yazılmaz: oraya yöneticisiz programlar da yazabilir, dosya schtasks okumadan değiştirilip
        // yönetici olarak başka bir komut çalıştırılabilirdi. Sadece yöneticilerin yazabildiği yeni bir klasör açılır.
        var taskFolder = AdminOnlyFolder();
        var file = Path.Combine(taskFolder, "gorev.xml");
        try
        {
            using (var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
            using (var writer = new StreamWriter(stream, Encoding.Unicode))
                writer.Write(xml);
            if (RunSchtasks($"/Create /TN \"{TaskName}\" /XML \"{file}\" /F") != 0)
                throw new InvalidOperationException("Başlangıç görevi kurulamadı.");
        }
        finally
        {
            try
            {
                Directory.Delete(taskFolder, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Silinemezse klasör kalır; ona da sadece yöneticiler erişebilir.
            }
        }
    }

    // ProgramData'da rastgele adlı yeni klasör: sahibi Yöneticiler, sadece Yöneticiler ve SYSTEM erişebilir (üst
    // klasörden izin almaz). Ad tahmin edilemediği için önceden oluşturulmuş bir klasör kullanılmaz.
    static string AdminOnlyFolder()
    {
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var security = new DirectorySecurity();
        security.SetOwner(administrators);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sid in new[] { administrators, system })
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));

        var folder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), $"Kopru-{Guid.NewGuid():N}");
        if (Directory.Exists(folder))
            throw new IOException("Görev klasörü açılamadı.");
        security.CreateDirectory(folder);
        return folder;
    }

    // Yöneticisiz programda Windows onay sorar.
    static void DeleteTask()
    {
        var arguments = $"/Delete /TN \"{TaskName}\" /F";
        if (Elevation.IsElevated)
        {
            RunSchtasks(arguments);
            return;
        }

        try
        {
            using var process = Process.Start(new ProcessStartInfo(Schtasks, arguments)
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
            });
            process?.WaitForExit();
        }
        catch (Win32Exception)
        {
            // Onay verilmedi: görev kalır.
        }
    }

    static int RunSchtasks(string arguments) => RunSchtasks(arguments, out _);

    // schtasks çıktısını konsolun eski kod sayfasıyla (Türkçede 857) yazar; yoldaki ö, ü bozulmasın.
    static int RunSchtasks(string arguments, out string output)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var oem = Encoding.GetEncoding(System.Globalization.CultureInfo.CurrentCulture.TextInfo.OEMCodePage);
        using var process = Process.Start(new ProcessStartInfo(Schtasks, arguments)
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = oem,
            StandardErrorEncoding = oem,
        }) ?? throw new InvalidOperationException("schtasks başlatılamadı.");
        var error = process.StandardError.ReadToEndAsync();
        output = process.StandardOutput.ReadToEnd();
        error.Wait();
        process.WaitForExit();
        return process.ExitCode;
    }
}

enum FirewallState { Allowed, Blocked, NoRule, Unknown }

// Telefonun Wi-Fi ile bağlanabilmesi için gelen bağlantı izni. Program güvenlik duvarına kural EKLEMEZ: imzasız bir
// exe'nin kendi kendine kural eklemesi Defender'ın davranış modelinde "savunmayı atlatma" sayılıyor ve exe karantinaya
// alınıyordu. İzni Windows verir: Köprü bağlantı beklemeye başlayınca Windows kendi "Erişime izin ver" penceresini
// açar. Burada kurallar sadece okunur; engel ya da eksik izin varsa kullanıcıya Windows'un ayar sayfası gösterilir.
static class FirewallRule
{
    const int DirectionIn = 1;
    const int ActionBlock = 0;
    const int ActionAllow = 1;

    // Şu anki ağ türü (Özel/Ortak) için bu exe'ye ait etkin kurallara bakar. Engel kuralı izinden önce gelir.
    public static FirewallState Check()
    {
        try
        {
            var policyType = Type.GetTypeFromProgID("HNetCfg.FwPolicy2");
            if (policyType == null)
                return FirewallState.Unknown;

            dynamic policy = Activator.CreateInstance(policyType)!;
            int current = policy.CurrentProfileTypes;
            bool allowed = false, blocked = false;
            foreach (dynamic rule in policy.Rules)
            {
                if (rule.Direction != DirectionIn || !rule.Enabled || ((int)rule.Profiles & current) == 0 ||
                    !string.Equals((string?)rule.ApplicationName, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (rule.Action == ActionBlock)
                    blocked = true;
                else if (rule.Action == ActionAllow)
                    allowed = true;
            }
            return blocked ? FirewallState.Blocked : allowed ? FirewallState.Allowed : FirewallState.NoRule;
        }
        catch (Exception e) when (e is COMException or InvalidCastException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        {
            return FirewallState.Unknown;
        }
    }

    // Windows'un "Uygulamaların güvenlik duvarından geçmesine izin ver" sayfası. Değişikliği kullanıcı kendisi yapar.
    public static void OpenSettings() =>
        Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "control.exe"), "/name Microsoft.WindowsFirewall /page pageConfigureApps"))?.Dispose();
}
