using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;

record SpeakerDevice(string Id, string Name, int Volume, bool Muted, bool Default);

// Bilgisayarın ses çıkışları: telefondan her birinin sesi ayrı ayarlanır, susturulur ya da varsayılan yapılır.
static class SpeakerDevices
{
    public static List<SpeakerDevice> List()
    {
        using var enumerator = new MMDeviceEnumerator();
        string? defaultId = null;
        if (enumerator.HasDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia))
        {
            using var current = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            defaultId = current.ID;
        }
        var list = new List<SpeakerDevice>();
        foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
        {
            using (device)
            {
                var volume = device.AudioEndpointVolume;
                list.Add(new SpeakerDevice(
                    device.ID, device.FriendlyName, (int)Math.Round(volume.MasterVolumeLevelScalar * 100), volume.Mute, device.ID == defaultId));
            }
        }
        return list.OrderByDescending(d => d.Default).ThenBy(d => d.Name, StringComparer.CurrentCulture).ToList();
    }

    // Geçersiz istekte hata metni, aksi halde null döner.
    public static string? SetVolume(string id, int percent)
    {
        if (percent is < 0 or > 100)
            return "Ses 0 ile 100 arasında olmalı.";
        return With(id, device =>
        {
            device.AudioEndpointVolume.MasterVolumeLevelScalar = percent / 100f;
            if (percent > 0)
                device.AudioEndpointVolume.Mute = false;
        });
    }

    public static string? SetMute(string id, bool muted) => With(id, device => device.AudioEndpointVolume.Mute = muted);

    // Windows'un ses ayarlarında yapılanın aynısı: bütün roller için varsayılan olur.
    public static string? MakeDefault(string id) => With(id, device =>
    {
        var policy = (IPolicyConfig)new PolicyConfigClient();
        try
        {
            foreach (var role in new[] { Role.Console, Role.Multimedia, Role.Communications })
                Marshal.ThrowExceptionForHR(policy.SetDefaultEndpoint(device.ID, role));
        }
        finally
        {
            Marshal.ReleaseComObject(policy);
        }
    });

    static string? With(string id, Action<MMDevice> change)
    {
        using var enumerator = new MMDeviceEnumerator();
        MMDevice device;
        try
        {
            device = enumerator.GetDevice(id);
        }
        catch (COMException)
        {
            return "Ses aygıtı bulunamadı.";
        }
        using (device)
        {
            if (device.State != DeviceState.Active)
                return "Ses aygıtı bağlı değil.";
            change(device);
        }
        return null;
    }

    // Belgelenmemiş ama Windows 7'den beri değişmeyen arayüz; ses ayarları ve EarTrumpet gibi programlar kullanıyor.
    [ComImport, Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9")]
    class PolicyConfigClient
    {
    }

    [ComImport, Guid("f8679f50-850a-41cf-9c72-430f290290c8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPolicyConfig
    {
        int GetMixFormat([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr format);
        int GetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string id, bool useDefault, IntPtr format);
        int ResetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string id);
        int SetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr endpointFormat, IntPtr mixFormat);
        int GetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string id, bool useDefault, IntPtr defaultPeriod, IntPtr minimumPeriod);
        int SetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr period);
        int GetShareMode([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr mode);
        int SetShareMode([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr mode);
        int GetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr key, IntPtr value);
        int SetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr key, IntPtr value);
        int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string id, Role role);
        int SetEndpointVisibility([MarshalAs(UnmanagedType.LPWStr)] string id, bool visible);
    }
}
