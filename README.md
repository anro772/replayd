# Replayd

A lightweight **instant-replay / replay-buffer** recorder for Windows — like AMD Instant Replay
or OBS's Replay Buffer, but small, gaming-first, and tuned for a Radeon (RDNA3) rig.

Replayd continuously keeps the **last _X_ seconds** of your screen + audio in a rolling on-disk
buffer. Press a global hotkey and it instantly saves that window to a clip. Capture, downscale,
and AV1 encode all run on the GPU's dedicated media engine, so it barely touches game FPS.

It also has an optional **in-game FPS overlay** (numpad `*`) that shows your true frame rate,
uncapped by your monitor's refresh — see [FPS overlay](#fps-overlay).

## How it works

```
ddagrab (Desktop Duplication, GPU) ─▶ [GPU/CPU convert+scale] ─▶ HW encoder (AV1/HEVC/H.264) ┐
                                                                                            ├─▶ 2s segment ring (mp4)
WASAPI desktop loopback + mic ─▶ mix to one 48 kHz track ─▶ ffmpeg stdin ─▶ AAC ────────────┘

global hotkey ─▶ concat the newest segments (stream copy, no re-encode) ─▶ Videos\Replayd\replay_*.mp4
```

- **Video:** one long-lived `ffmpeg` process captures the desktop and encodes with the best hardware
  encoder for your GPU (auto-detected — see below).
- **Audio:** desktop sound (WASAPI loopback) and your mic are mixed in-process into a single track.
- **Buffer:** a rotating ring of ~2-second segments on disk. Only the ring is kept; older footage rolls off.
- **Save:** a short-lived `ffmpeg` stream-copies the newest segments into a clip — near-instant, lossless.

## GPU support (auto-detected)

Replayd detects your display GPU at launch and picks the pipeline; the chosen encoder is shown as a
badge in the **Video** panel.

| GPU | Encoder (preferred → fallback) | Pipeline |
|-----|-------------------------------|----------|
| **AMD** (RDNA3+) | `av1_amf` → `hevc_amf` → `h264_amf` | Native res stays fully on the GPU (`ddagrab → av1_amf`). |
| **NVIDIA** (RTX 40 = AV1) | `av1_nvenc` → `hevc_nvenc` → `h264_nvenc` | `ddagrab → download → convert → nvenc`. |
| Other / no HW encoder | `libx264` (CPU) | Software fallback. |

**Color:** the desktop is full-range RGB. AMD's `av1_amf` converts it straight from a D3D11 texture,
honouring the `-color_range tv` Replayd passes, so AMD + *Native* is zero-copy on the GPU. Every scaled
mode (and all NVIDIA/CPU paths) does an explicit, color-correct full→limited conversion. Replayd
deliberately does **not** use `scale_d3d11` — it does a wrong range conversion that crushes the blacks.

> ⚠️ **The ffmpeg version matters — use 8.x.** This path is narrow in both directions:
>
> | ffmpeg | AMF accepts BGRA | `ddagrab → av1_amf` | `-color_range tv` honoured |
> |--------|------------------|---------------------|----------------------------|
> | ≤ 7.x  | **no**           | **fails to start**  | n/a                        |
> | 8.0 / 8.1 | yes           | works               | **yes** (black 16 / white 235) |
> | 9.0+   | yes              | works               | **no** — full range tagged `pc` (black 1 / white 254) |
>
> On **7.x and older** the AMF encoders reject BGRA entirely (`Format of input frames context (bgra) is
> not supported by AMF`), so ffmpeg exits immediately, `BufferEngine` restarts it 5 times and then
> disarms the buffer — it looks like "nothing buffered, then it un-arms itself". On **9.0+** it runs but
> emits full-range video, and players that assume limited range crush the darkest 16 levels to black.
>
> Also note `hevc_amf` is **not** range-correct on this direct path in any 8.x build tested (it emits
> 1 / 254 `pc` while `av1_amf` emits 16 / 235 `tv`). The default `Encoder = "auto"` picks `av1_amf` on
> AMD, so the default is fine; explicitly selecting **HEVC** will have crushed blacks.

## Requirements

- Windows 10/11, x64.
- A GPU with a hardware encoder (**AMD** AMF, **NVIDIA** NVENC) for best performance; otherwise it falls
  back to CPU `libx264`.
- **.NET 9 Desktop Runtime** (framework-dependent build) — or use the self-contained installer, which bundles it.
- **ffmpeg 8.x** with `ddagrab` and your GPU's encoder. **Not 7.x or older, not 9.0+** — see the color
  warning above. Known-good: BtbN `n8.1.2-34-g9b6c8969e0`
  (`ffmpeg-n8.1.2-34-g9b6c8969e0-win64-gpl-8.1.zip`), which is what the installer ships.
  Replayd finds ffmpeg in this order: `.\ffmpeg\ffmpeg.exe` next to the app → `PATH` → a winget gyan.dev install.

  Verify a candidate binary before bundling it. This must run against **D3D11 BGRA frames** — testing
  with software BGRA is misleading, because ffmpeg silently inserts a CPU `scale` filter that converts
  the range correctly even on builds where AMF would not:

  ```powershell
  $src = "color=c=black:s=1920x1080:r=60:d=1,drawbox=x=960:y=0:w=960:h=1080:color=white:t=fill,format=bgra"
  ffmpeg -init_hw_device d3d11va=hw -filter_hw_device hw -f lavfi -i $src -vf hwupload `
    -c:v av1_amf -b:v 40M -color_range tv -colorspace bt709 -y probe.mp4   # must exit 0
  ffprobe -v error -select_streams v:0 -show_entries stream=color_range -of csv=p=0 probe.mp4  # must print: tv
  ```

## Build & run

```powershell
# dev run (uses ffmpeg from PATH / winget if not bundled)
dotnet run -c Release

# framework-dependent single-file exe
dotnet publish -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true

# self-contained (bundles the .NET runtime; what the installer ships)
dotnet publish -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true
```

Drop `ffmpeg.exe` at `.\ffmpeg\ffmpeg.exe` before building the installer — the Inno script ships it to
`{app}\ffmpeg\`. Note the build does **not** copy it into the publish output, so a freshly published
`Replayd.exe` run straight from `bin\...\publish\` will not find ffmpeg and will exit with an error
dialog. To run the portable exe, copy the `ffmpeg\` folder next to it or put ffmpeg on `PATH`.

### Installer

Put `ffmpeg.exe` at `.\ffmpeg\ffmpeg.exe`, do the self-contained publish above, then:

```
"C:\Program Files (x86)\Inno Setup 6\ISCC.exe" installer\Replayd.iss
```

`ISCC.exe` is not always there — a `winget install JRSoftware.InnoSetup` lands it per-user instead:

```powershell
"$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe" installer\Replayd.iss
```

Produces `installer\Output\Replayd-Setup-<ver>.exe` (per-user, no admin prompt).

## Settings

- **Buffer length** — seconds kept ready (default 30).
- **Video** — resolution (Native / 1080p / 720p), frame rate (30/60), capture monitor, bitrate.
  File size follows the **bitrate**, not the resolution (VBR), so *Native* costs the same as *1080p*
  at a given bitrate and looks sharper. **Native is the default** — it's pixel-exact and, on AMD, fully
  on the GPU. The scaled modes downscale on the CPU (correct color, a little more CPU).
- **Audio** — microphone device, desktop volume, mic volume (mixed to one track).
- **Save hotkey** — click to rebind (default `Ctrl + Alt + F10`). Works while a game has focus.
- **FPS overlay** — toggle checkbox + its own rebindable hotkey (default numpad `*`). See below.
- **Clips folder**, **Arm on launch**, **Run at startup**.

## FPS overlay

An optional counter that shows the foreground game's frame rate in the top-left corner. Toggle it
with numpad `*` (rebindable), the tray menu, or the checkbox in the app.

- **True present rate, uncapped by refresh.** It counts the game's `Present()` calls via ETW — the
  same technique PresentMon/RivaTuner use — so a 240 fps game reads 240, not your monitor's Hz. This
  is why it needs the helper service below; the earlier screen-capture approach was stuck at refresh rate.
- **Runs off a small Windows service** (`ReplaydFps`) that the installer registers. An ETW session
  needs admin, so the service holds that once at install; **Replayd itself stays non-elevated** with no
  UAC prompt. A per-user install (no admin) skips the service and the overlay simply stays dark.
- **Costs nothing when off**, and when on but not in a game it does no work at all.
- **Borderless / windowed-fullscreen only**, like the capture. A true exclusive-fullscreen game
  bypasses the Windows compositor, so no overlay (Replayd's, Steam's, Discord's) can draw over it
  without injecting — which anti-cheats ban. Switch the game to Borderless and it appears.
- Updates once a second; you may occasionally see a single frame read roughly double before it
  settles — an artifact of ETW delivering present events in ~1 s batches.

## Notes & limitations

- **Exclusive-fullscreen** games aren't captured by the Desktop Duplication API (same as OBS without a
  game-capture hook). Run games in **borderless / windowed-fullscreen**.
- Output is **MP4 (AV1 + AAC)**. AV1 needs a modern player; some apps (e.g. Discord inline preview) may not decode it.
- The saved clip length rounds to the segment size (~2 s) and may miss up to ~2 s of the freshest tail.
- The buffer writes ~a couple MB/s while armed; it only needs to run while you're gaming (hence the on/off toggle).
