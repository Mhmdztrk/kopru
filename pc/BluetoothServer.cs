using System.IO;
using Windows.Devices.Bluetooth.Rfcomm;
using Windows.Networking.Sockets;

// Telefondaki uygulamanın bağlandığı Bluetooth (RFCOMM) servisleri.
// Güvenliği Windows'un eşleştirmesi sağlar: sadece eşleşmiş telefon bağlanabilir, bağlantı şifrelidir.
// Kontrol ayrı serviste: aynı telefondan aynı kanala ikinci bağlantı açılamaz, mikrofon da akıyor olabilir.
sealed class BluetoothServer(
    AudioSink sink, VoiceSettings voice, PcControl control, CompanionHub companion, bool micEnabled) : IDisposable
{
    // Android tarafındaki Connection.kt ile aynı olmalı.
    static readonly Guid MicServiceId = new("5f0e2c1a-7b3d-4e58-9a61-3c2d8f4b1e77");
    static readonly Guid ControlServiceId = new("7c1d9e42-3a6f-4b8d-8e15-9f2a6c0d4b31");
    static readonly Guid SpeakerServiceId = new("a2e6f0b7-58c4-4d19-b3a7-6e1f8c2d9047");
    static readonly Guid CompanionServiceId = new("c4a1d7e2-96b3-4f0a-8d52-1e7b3f6a0c58");

    readonly List<(RfcommServiceProvider Provider, StreamSocketListener Listener)> _services = [];

    public async Task StartAsync()
    {
        if (micEnabled)
        {
            await StartServiceAsync(MicServiceId, HandleMicAsync);
            await StartServiceAsync(SpeakerServiceId, HandleSpeakerAsync);
            await StartServiceAsync(CompanionServiceId, (input, output) => companion.RunAsync(input, output, AudioLink.Bluetooth, CancellationToken.None));
        }
        await StartServiceAsync(ControlServiceId, HandleControlAsync);
    }

    async Task StartServiceAsync(Guid id, Func<Stream, Stream, Task> handler)
    {
        var provider = await RfcommServiceProvider.CreateAsync(RfcommServiceId.FromUuid(id));
        var listener = new StreamSocketListener();
        listener.ConnectionReceived += (sender, e) => _ = HandleAsync(e.Socket, handler);
        await listener.BindServiceNameAsync(
            provider.ServiceId.AsString(), SocketProtectionLevel.BluetoothEncryptionWithAuthentication);
        provider.StartAdvertising(listener, radioDiscoverable: false);
        _services.Add((provider, listener));
    }

    static async Task HandleAsync(StreamSocket socket, Func<Stream, Stream, Task> handler)
    {
        try
        {
            using (socket)
            await using (var input = socket.InputStream.AsStreamForRead(0))
            await using (var output = socket.OutputStream.AsStreamForWrite(0))
                await handler(input, output);
        }
        catch (Exception e) when (LinkProtocol.IsDisconnect(e))
        {
            // Telefon bağlantıyı kesti.
        }
    }

    async Task HandleMicAsync(Stream input, Stream output)
    {
        var hello = await LinkProtocol.ReadHelloAsync(input, CancellationToken.None);
        if (hello.Kind == LinkProtocol.AudioStream)
        {
            await LinkProtocol.RunAudioAsync(
                input, output, hello.SampleRate, AudioLink.Bluetooth, sink, voice, CancellationToken.None);
        }
    }

    async Task HandleSpeakerAsync(Stream input, Stream output)
    {
        var hello = await LinkProtocol.ReadHelloAsync(input, CancellationToken.None);
        if (hello.Kind == LinkProtocol.SpeakerStream)
            await SpeakerFeed.RunAsync(input, output, hello.SampleRate, CancellationToken.None);
    }

    Task HandleControlAsync(Stream input, Stream output) =>
        ControlProtocol.RunAsync(input, output, control, CancellationToken.None);

    public void Dispose()
    {
        foreach (var (provider, listener) in _services)
        {
            provider.StopAdvertising();
            listener.Dispose();
        }
        _services.Clear();
    }
}
