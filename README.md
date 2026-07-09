# Replayd

A lightweight **instant-replay / replay-buffer** recorder for Windows — like AMD Instant Replay
or OBS's Replay Buffer, but small, gaming-first, and tuned for a Radeon (RDNA3) rig.

Replayd continuously keeps the **last _X_ seconds** of your screen + audio in a rolling on-disk
buffer. Press a global hotkey and it instantly saves that window to a clip. Capture, downscale,
and AV1 encode all run on the GPU's dedicated media engine, so it barely touches game FPS.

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

**Color:** the desktop is full-range RGB. AMD's `av1_amf` converts it correctly straight from a D3D11
texture, so AMD + *Native* is zero-copy on the GPU. Every scaled mode (and all NVIDIA/CPU paths) does an
explicit, color-correct full→limited conversion. Replayd deliberately does **not** use `scale_d3d11` —
it does a wrong range conversion that crushes the blacks.

## Requirements

- Windows 10/11, x64.
- A GPU with a hardware encoder (**AMD** AMF, **NVIDIA** NVENC) for best performance; otherwise it falls
  back to CPU `libx264`.
- **.NET 9 Desktop Runtime** (framework-dependent build) — or use the self-contained installer, which bundles it.
- **ffmpeg** with `ddagrab` and your GPU's encoder (a gyan.dev *full* build has them all).
  Replayd finds ffmpeg in this order: `.\ffmpeg\ffmpeg.exe` next to the app → `PATH` → a winget gyan.dev install.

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

To bundle ffmpeg into the app, drop `ffmpeg.exe` at `.\ffmpeg\ffmpeg.exe` before publishing — the
project copies it next to the output exe.

### Installer

Put `ffmpeg.exe` at `.\ffmpeg\ffmpeg.exe`, do the self-contained publish above, then:

```
"C:\Program Files (x86)\Inno Setup 6\ISCC.exe" installer\Replayd.iss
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
- **Clips folder**, **Arm on launch**, **Run at startup**.

## Notes & limitations

- **Exclusive-fullscreen** games aren't captured by the Desktop Duplication API (same as OBS without a
  game-capture hook). Run games in **borderless / windowed-fullscreen**.
- Output is **MP4 (AV1 + AAC)**. AV1 needs a modern player; some apps (e.g. Discord inline preview) may not decode it.
- The saved clip length rounds to the segment size (~2 s) and may miss up to ~2 s of the freshest tail.
- The buffer writes ~a couple MB/s while armed; it only needs to run while you're gaming (hence the on/off toggle).
