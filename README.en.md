<p align="center"><img src="logo.png" width="112" alt="Köprü logo"></p>

<h1 align="center">Köprü</h1>

<p align="center">Connects an Android phone to a Windows PC and a Google TV: microphone, camera, remote control, screen and file sharing.</p>

<p align="center"><a href="README.md">Türkçe</a> | <b>English</b></p>

---

Köprü means "bridge" in Turkish. The app's interface is currently in Turkish.

## What it does

- **Microphone:** The phone becomes the PC's microphone (push-to-talk, one tap from the notification shade).
- **Webcam:** The phone's camera shows up as a camera on the PC (1080p, flash, photos).
- **Audio:** Listen to the PC's sound on the phone.
- **Remote control:** Touchpad, keyboard, presentation remote, volume and lighting controls, waking the PC remotely.
- **Screen:** See and control the PC screen from the phone. The zoomed-in area is sharpened; multiple monitors are supported.
- **Files and clipboard:** Send files (with time remaining), open a folder on the phone from the PC, sync the clipboard.
- **Notifications, calls and SMS:** Phone notifications, incoming calls and SMS on the PC (optional, off by default).
- **PC to PC:** Find other Köprü PCs on the network, move the mouse across screen edges to another PC, drag and drop files.
- **Google TV:** Control the TV from the phone and the PC like a remote, even like a mouse; see the TV screen with the Köprü TV app.

It connects over Wi-Fi, USB, Bluetooth or the internet (through the user's own tunnel). Devices pair once, with a QR
code or by approving a matching six-digit number on both screens. All connections are TLS-encrypted and pinned to the
certificate exchanged during pairing. No accounts, no ads, no tracking: data only travels between your own paired devices.

## Screenshots

**Phone:** Connection, Microphone, Remote and Share tabs

<p align="center">
  <img src="docs/ekranlar/telefon-baglanti.png" width="23%" alt="Phone: Connection tab, connected to the PC">
  <img src="docs/ekranlar/telefon-mikrofon.png" width="23%" alt="Phone: Microphone tab">
  <img src="docs/ekranlar/telefon-kumanda.png" width="23%" alt="Phone: Remote tab">
  <img src="docs/ekranlar/telefon-paylas.png" width="23%" alt="Phone: Share tab">
</p>

**Windows program:** Microphone, Phone and mouse sharing between PCs

<p align="center">
  <img src="docs/ekranlar/bilgisayar-mikrofon.png" width="32%" alt="Windows program: Microphone page">
  <img src="docs/ekranlar/bilgisayar-telefon.png" width="32%" alt="Windows program: Phone page">
  <img src="docs/ekranlar/bilgisayar-bilgisayarlar.png" width="32%" alt="Windows program: mouse and keyboard sharing between PCs">
</p>

## Download

Get the latest version from [Releases](https://github.com/Mhmdztrk/kopru/releases/latest):

| File | For | Requirements |
|---|---|---|
| `Kopru-<version>.exe` | Windows PC | Windows 10/11, [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) |
| `Kopru-<version>.apk` | Android phone | Android 8.0 or later |
| `KopruTV-<version>.apk` | Google TV / Android TV (optional) | To see the TV screen and control it like a mouse |

The files are not code-signed yet, so Windows SmartScreen and Android may ask for confirmation.

## Folders

| Folder | Contents | Technology |
|---|---|---|
| [`pc/`](pc) | Windows program | .NET 10, WPF, DXGI screen capture, WIC JPEG |
| [`android/`](android) | Phone app (`app.kopru`) | Kotlin, Android 8.0+ (targets Android 16) |
| [`tv/`](tv) | Köprü TV, the Google TV app (`app.kopru.tv`) | Kotlin, Android TV 8.0+ |
| [`play/`](play) | Google Play declarations and privacy policy | Markdown, HTML |
| [`docs/`](docs) | Network pairing protocol, screenshots | Markdown |

TV side design and protocol: [`tv/TASARIM.md`](tv/TASARIM.md). Network pairing: [`docs/eslesme.md`](docs/eslesme.md)
(both in Turkish).

## Building

**Windows program** (.NET 10 SDK):

```bash
cd pc
dotnet publish -c Release -o ../dist/pc
```

The resulting `Kopru.exe` is a single file; the PC it runs on needs the .NET 10 Desktop Runtime.

**Phone and TV apps** (JDK 17+, Android SDK 36):

```bash
cd android
./gradlew :app:assembleRelease   # APK: app/build/outputs/apk/release
./gradlew :app:bundlePlay        # Google Play bundle (.aab): app/build/outputs/bundle/play
```

```bash
cd tv
./gradlew assembleRelease
./gradlew bundlePlay
```

`assembleRelease` signs with the debug key (so it installs over the version on the phone). `bundlePlay` reads the
Google Play upload key from `imza/imza.properties`. That folder is not in the repository and is backed up separately.
The project builds without it: only `bundlePlay` needs the key.

## Ports

| Port | Use |
|---|---|
| 8765 | Server on the PC (web page and pairing) |
| 8766 | TLS connections from the phone and other PCs |
| 8767 | Local entry for the internet tunnel (127.0.0.1 only) |
| 8768 (UDP) | Finding other Köprü PCs on the network |
| 8769 (UDP) | The phone finding the PC on the network |
| 8775 | Köprü TV (on the TV) |
| 6466, 6467 | Google TV's own remote control service |

## Not in the repository

- `dist/`: the distributed exe, APK and aab files.
- `imza/`: the Google Play upload key and its password.
- Build folders (`bin`, `obj`, `build`, `.gradle`).

## Security

Please report security issues privately instead of opening a public issue: see [`SECURITY.md`](SECURITY.md).

## License

The code is licensed under the [Apache License 2.0](LICENSE) (Copyright 2026 Muhammed Enes Öztürk). Third-party
libraries and attributions are listed in [`NOTICE`](NOTICE).

The "Köprü" name, the Köprü and Köprü TV logos and the app icons are not covered by this license: modified or
redistributed versions must be published under a different name and icon.
