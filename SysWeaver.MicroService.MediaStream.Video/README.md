# SysWeaver.MicroService.MediaStream.Video

[⬆ SysWeaver overview](../README.md)

> Streams the screen of the computer: captured, scaled and encoded by the graphics card, and only when something changes.

| | |
|---|---|
| **Layer** | Media |
| **Kind** | Library (loaded by name) |

## Purpose

The operating system specific part of the `Screen` source of [SysWeaver.MicroService.MediaStream](../SysWeaver.MicroService.MediaStream/README.md). Windows 11 / Windows Server 2022 or later.

## Using it

Reference the project (nothing else is needed, it's found by name) and add a stream:

```json
{
  "Id": "7d2c5f0e-3b0a-4c55-9a51-00000000000c",
  "Name": "Screen",
  "Auth": "admin",
  "Source": { "Type": "Screen", "MaxWidth": 1920, "Chroma444": false }
}
```

`Auth` decides who can see everything on the screen: `""` is any signed in user. All options are in [`MediaStreamScreen.cs`](../SysWeaver.MicroService.MediaStream/Screen/MediaStreamScreen.cs), `MediaStreamScreen.GetScreens()` lists the screens.

## How it works

```mermaid
flowchart LR
  D["Desktop duplication"] --> V["Video processor<br/>scale, rotate, pointer, NV12"] --> E["Encoder<br/>NVENC, Quick Sync, AMF"] --> S["MediaStream"]
  D -.->|without it| C["Copy to memory"] -.-> X["NVENC or x264"] -.-> S
```

- The picture stays in graphics memory until it's compressed.
- Nothing is captured or encoded while the screen is still, except one (tiny) picture per second that says that the stream is alive. A change is sent at once.
- Several streams of the same screen (other sizes, 4:4:4) share the capture: Windows only allows one per process.
- The capture runs only while somebody watches, like all sources.

### 4:4:4

Video normally has the color in half the resolution, seen as bleeding on small colored text. `"Chroma444": true` keeps it all (H.264 High 4:4:4 Predictive).

- Plays in Chrome and Edge. Other browsers may not be able to: define a second stream without it.
- NVIDIA cards can encode it. If the screen is on another card, the pictures are copied to the NVIDIA card, and without one the cpu encodes.

## Limitations and considerations

- A Windows service has no access to the screen: the application must run in the session of the user. The same for a disconnected remote desktop.
- The lock screen and UAC prompts can't be captured, viewers see "The screen is locked" until it's over.
- Programs can hide their windows from captures, and protected video is black.
- No sound.
- H.264 hardware is limited to 4096 pixels: larger screens are scaled down.
- The text pointer inverts what's below it, that is shown as black with a white outline.
- AMD cards are supported in the code (AMF) but haven't been tested.

## Another operating system

Add `<OS>Screens` (ex: `LinuxScreens`) in the namespace `SysWeaver.MicroService.MediaStreamSource`: an `IMediaStreamScreens` that returns a `MediaStreamScreenCapture`. When to capture, encoding, timing and reconnecting are common.

## Folder layout

| Folder | |
|---|---|
| `Windows/` | `WindowsScreens` (list and open), `ScreenDuplication` (capture), `DxConverter` (video pictures), `PointerShape`, `Dx` (Direct3D) |

## Relationships

- Used by [SysWeaver.MicroService.MediaStream](../SysWeaver.MicroService.MediaStream/README.md), uses the ffmpeg of [SysWeaver.Media.Video](../SysWeaver.Media.Video/README.md)
- Example: `Examples/MediaStreamExample` in SysWeaver.Tests
