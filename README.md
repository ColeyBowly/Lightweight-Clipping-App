# LiteClip

A light instant-replay clipper for Windows 11. It sits in the tray, keeps the last minute (or however long you want) of your screen and audio, and saves it as an MP4 when you press a hotkey. Open the window to browse, play, trim and share your clips. There's no overlay, no uploading and no social feed.

## Why it's light

- **Capture stays on the GPU.** The screen is grabbed with Windows Graphics Capture (or Desktop Duplication as a fallback) straight into GPU memory.
- **Encoding uses NVENC**, the dedicated video-encoder chip on NVIDIA cards. It's separate from the 3D cores your games use, so the game barely notices.
- **No overlay or preview rendering.** Those are what usually eat GPU time in apps like Medal.
- **The window only exists while it's open.** The clip library runs in WebView2, the Edge engine built into Windows 11. Closing the window destroys it completely, so it uses no memory or GPU while you play. Recording keeps going in the tray.
- **The app itself is a ~50 KB .NET Framework exe** (built into Windows 11, nothing to install). Recording runs in one `ffmpeg.exe` process.
- **The replay buffer is on disk** as small 2-second chunks that get overwritten in a loop, so RAM use stays low no matter how long the clips are.

## Using it

1. Run `LiteClip.exe`. The clip library opens, and a red dot in the system tray shows it's recording.
2. Press **Alt+F10** to save the last 60 seconds. You'll hear a short chime.
3. Clips go to `Videos\Clips\<game name>`. Click the tray dot to open the library.

### The library window

- **Library**: thumbnails grouped by day, with a folder per game in the sidebar, plus favorites, search and sort. Hover a clip to preview it.
- **Player**: click a clip. Space plays or pauses, the arrow keys jump 5 s, `,` and `.` step one frame, and F favorites the clip.
- **Trim**: drag the amber handles on the timeline under the video (or press I and O), then **Save trimmed copy**. The fast cut is instant. Tick *Frame-exact* to re-encode on NVENC instead.
- **Share**: drag the clip straight into Discord, use **Copy file** and paste it, or **Shrink to 10 MB / 50 MB** to fit Discord's upload limits.
- **Audio**: if the mic is on its own track, Game and Mic sliders let you balance them, and **Save with this mix** bakes it into the file.
- **File**: rename by clicking the title, move a clip to another game, show it in Explorer, or delete it (it goes to the Recycle Bin).

In **Settings** you can change:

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
| Microphone | Off on a fresh install (can be mixed into game audio or kept as a separate track) |
| Encoder | Auto: NVIDIA NVENC, then AMD AMF, then Intel Quick Sync, then CPU (x264, capped at 1080p) |
| Folder per game | On |
| Start with Windows | Off (starts quietly in the tray when on) |

Settings live in `%APPDATA%\LiteClip\settings.ini`. The log is at `%LOCALAPPDATA%\LiteClip\liteclip.log` (tray menu > Open log).

## Requirements

- Windows 10 1903+ / Windows 11
- A GPU video encoder is strongly recommended: NVIDIA (GTX 900 or newer), AMD (RX 400 or newer) or Intel (6th gen or newer). LiteClip tests which one works at startup and falls back to the next if one fails. Without one it encodes on the CPU, which is much heavier.
- Microsoft Edge WebView2 Runtime (comes with Windows 11)
- `ffmpeg.exe` next to `LiteClip.exe` (`scripts/package.ps1` downloads it). It needs a 2025-or-newer build, because the `gfxcapture` source is new.

## Importing from Medal

Click **Import from Medal** in the library. LiteClip reads Medal's clip folder from `%APPDATA%\Medal\store\settings.json` (falls back to `Videos\Medal` or `C:\Medal`), or you can choose a folder. Clips are copied (or moved) into `<clips folder>\<game>\`, keeping their dates. Clips already imported are skipped, so it's safe to run again.

## Sharing it with a friend

Send the whole `LiteClip` folder as a zip (`scripts/package.ps1` makes `dist\LiteClip-<version>.zip`, and pushing a `v*` tag publishes it as a GitHub release). It includes `READ ME FIRST.txt`. The exe isn't code-signed, so Windows SmartScreen may warn the first time: unblock the zip (Properties > Unblock) before extracting, or click **More info > Run anyway**.

## Updates

LiteClip asks GitHub for the latest release each time its window opens, and shows an **Update** button if there's a newer one (also under Settings > General). Clicking it downloads `LiteClip-update-<version>.zip`, checks its SHA-256 against GitHub's, swaps the files and restarts. If anything goes wrong, the old files are put back. Friends' copies can only see releases while this repo is public.

To publish a version: raise `<Version>` in `src/LiteClip/LiteClip.csproj`, edit `package/WHATS NEW.md`, merge to `main`, then make a release on GitHub (Releases > Draft a new release) with a matching new tag such as `v0.4.0`. GitHub Actions builds the zips and adds them a few minutes later.

## Bug reports

**Report a bug** posts the message, app version, main settings and (if ticked) the end of the log to a Discord channel. To turn it on, create a webhook for the channel and save its URL as a repository secret named `LITECLIP_REPORT_URL` (Settings > Secrets and variables > Actions). It's built into the exe, so someone determined could dig it out; if it's ever spammed, delete the webhook and release a version with a new one. Builds without the secret hide the button.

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

Audio is captured in the app with WASAPI and fed to ffmpeg through named pipes. The audio feeds are locked to the wall clock, so gaps are padded with silence, and video follows the capture source's own timestamps, which run on the same steady clock, so they stay in sync over long sessions. The system clock is only read once, to line the two up, because Windows adjusts it. After the PC sleeps or an audio device drops out, capture restarts by itself. If the default audio device changes (say you plug in a headset), capture restarts automatically.

## Troubleshooting

- **Tray dot is grey / "Capture stopped"**: open the log. With Capture method on *Auto*, if Windows Graphics Capture fails twice in a row it falls back to Desktop Duplication.
- **Hotkey doesn't work in a game**: some games running as admin block hotkeys from non-admin apps. Run LiteClip as admin too, or pick a different key.
- **Exclusive-fullscreen games show black**: switch the game to borderless/windowed fullscreen, or try the other capture method.
