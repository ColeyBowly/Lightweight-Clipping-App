# LiteClip

A tiny instant-replay clipper for Windows 11. It sits in the tray, keeps the last minute (or however long you want) of your screen and audio, and saves it as an MP4 when you press a hotkey. Nothing else: no overlay, no uploads, no social feed, no in-app editor.

## Why it's light

- **Capture stays on the GPU.** The screen is grabbed with Windows Graphics Capture (or Desktop Duplication as a fallback) straight into GPU memory.
- **Encoding uses NVENC**, the dedicated video-encoder chip on NVIDIA cards. It's separate from the 3D cores your games use, so the game barely notices.
- **No overlay or preview rendering.** Those are what usually eat GPU time in apps like Medal.
- **The app itself is a ~50 KB .NET Framework exe** (built into Windows 11, nothing to install). Recording runs in one `ffmpeg.exe` process.
- **The replay buffer is on disk** as small 2-second chunks that get overwritten in a loop, so RAM use stays low no matter how long the clips are.

## Using it

1. Run `LiteClip.exe`. A red dot appears in the system tray, which means it's recording.
2. Press **Alt+F10** to save the last 60 seconds. You'll hear a short chime.
3. Clips go to `Videos\Clips`. Double-click the tray icon to open that folder.

Right-click the tray icon for **Settings**, where you can change:

| Setting | Default |
|---|---|
| Clip length | 60 s |
| Hotkey | Alt+F10 |
| Resolution | Native (or scale to 1440p / 1080p / 720p on the GPU) |
| Frame rate | 60 fps |
| Bitrate | 40 Mbps |
| Codec | H.264 (or HEVC for smaller files) |
| Monitor | Primary |
| Game/desktop audio | On |
| Microphone | Mixed into game audio (or off, or a separate track) |
| Start with Windows | Off |

Settings live in `%APPDATA%\LiteClip\settings.ini`. The log is at `%LOCALAPPDATA%\LiteClip\liteclip.log` (tray menu > Open log).

## Requirements

- Windows 10 1903+ / Windows 11
- An NVIDIA GPU with NVENC (GTX 900 series or newer) and a recent driver
- `ffmpeg.exe` next to `LiteClip.exe` (`scripts/package.ps1` downloads it). It needs a 2025-or-newer build, because the `gfxcapture` source is new.

## Building

Needs the .NET SDK (8 or newer). It targets .NET Framework 4.8, so the output runs without any runtime install.

```powershell
.\scripts\package.ps1   # builds and puts LiteClip + ffmpeg.exe in dist\LiteClip
```

GitHub Actions builds the same package on every push. Grab it from the run's **Artifacts**.

## How it works

```
gfxcapture (GPU) -> timestamp vs wall clock -> fps -> h264_nvenc -+
WASAPI loopback -> named pipe -> AAC ----------------------------+-> 2 s MPEG-TS segments (ring on disk)
WASAPI mic      -> named pipe -> AAC (mixed or separate track) --+
hotkey -> join newest segments -> trim to last N s -> MP4 (stream copy, no re-encode)
```

Audio is captured in the app with WASAPI and fed to ffmpeg through named pipes. The audio feeds are locked to the wall clock, so gaps are padded with silence, and video frames are stamped with the same clock, which keeps them in sync over long sessions. If the default audio device changes (say you plug in a headset), capture restarts automatically.

## Troubleshooting

- **Tray dot is grey / "Capture stopped"**: open the log. With Capture method on *Auto*, if Windows Graphics Capture fails twice in a row it falls back to Desktop Duplication.
- **Hotkey doesn't work in a game**: some games running as admin block hotkeys from non-admin apps. Run LiteClip as admin too, or pick a different key.
- **Exclusive-fullscreen games show black**: switch the game to borderless/windowed fullscreen, or try the other capture method.
