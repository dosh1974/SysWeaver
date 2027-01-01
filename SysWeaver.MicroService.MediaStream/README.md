# SysWeaver.MicroService.MediaStream

[⬆ SysWeaver overview](../README.md)

> Live video in the browser: IP cameras, web cameras, files or your own data as streams with their own access rights, well below a second behind.

| | |
|---|---|
| **Layer** | Media |
| **Kind** | Micro service |

## Purpose

Defines live streams on the server, serves each one at `streams/<guid>` and has the player that shows them. Any number of viewers share one connection to the camera.

## How it fits into SysWeaver

```mermaid
flowchart LR
  Cam["Camera / file<br/>rtsp, http, dshow ..."] --> Src["FfmpegStreamSource<br/>SysWeaver.Media.Video"]
  Code["Your code"] --> S
  Src -->|Push| S["MediaStream<br/>buffer"]
  S -->|Download| H["streams/&lt;guid&gt;"]
  H --> P["Sw.StreamPlayer<br/>mediaStream/"]
```

The controls of the player page are the ones of the media viewer ([SysWeaver.MicroService.Media](../SysWeaver.MicroService.Media/README.md), `CreateChrome` with the `Live` option), so `MediaService` must also be registered.

## Using it

```json
{ "Type": "SysWeaver.MicroService.MediaService, SysWeaver.MicroService.Media" },
{
  "Type": "SysWeaver.MicroService.MediaStreamService, SysWeaver.MicroService.MediaStream",
  "Params": {
    "Streams": [
      {
        "Id": "7d2c5f0e-3b0a-4c55-9a51-000000000004",
        "Name": "Entrance",
        "Auth": "cameras",
        "Source": { "Type": "IpCamera", "Host": "192.168.1.20", "Credentials": { "CredFile": "$(KeyFolder)/camera.txt" } }
      }
    ]
  }
}
```

- `mediaStream/StreamView.html?id=<guid>` shows a stream (`&no_controls`, `&no_stats`, `&muted`), `mediaStream/Streams.html` lists the streams the user may watch.
- `Auth`: comma separated tokens, any is enough. `""` (default) = any signed in user, `null` = public. It's checked when a viewer connects and all the time while the stream is watched.
- The source runs while somebody watches (`AlwaysOn` to change that).
- All options are described in [`MediaStreamParams.cs`](MediaStreamParams.cs) and in the files of the sources below.

### Sources

`Type` in `Source` selects one:

| `Type` | | Main options |
|---|---|---|
| [`IpCamera`](Source/MediaStreamIpCamera.cs) | A network camera. It's asked for the addresses of its streams (ONVIF) | `Host`, `Credentials`, `Stream` (0 = largest picture, 1 = next ...), `Path` for a camera without ONVIF |
| [`WebCamera`](Source/MediaStreamWebCamera.cs) | A camera connected to the server (Windows, Linux) | `Device` (a part of the name, default: the first), `Width`, `Height`, `FrameRate` |
| [`Url`](Source/MediaStreamUrl.cs) (default) | Anything that ffmpeg can open: rtsp, http, rtmp, srt, files | `Url`, `Format`, `Options`, `Loop` |
| [`TestPattern`](Source/MediaStreamTestPattern.cs) | A generated picture with a clock | `Width`, `Height`, `FrameRate`, `Sound` |
| [`Screen`](Screen/MediaStreamScreen.cs) | The screen of the server (Windows). Needs a reference to [SysWeaver.MicroService.MediaStream.Video](../SysWeaver.MicroService.MediaStream.Video/README.md) | `Screen`, `MaxWidth`, `MaxHeight`, `FrameRate`, `Cursor`, `Chroma444`, `Encoder`, `Quality` |

All but `Screen` have `Video` / `Audio` (`Auto`, `Encode`, `Copy`, `None`) and the quality used when encoding.

Your own: inherit from `MediaStreamSourceParams`, return an `IMediaStreamSource` from `CreateSource`, and use the name of the type: `"Type": "MyNamespace.MySource, MyAssembly"`. For something that ffmpeg reads, inherit from `MediaStreamFfmpegParams` and only return what to open: reconnecting, encoding and timing are included.

### From code

```csharp
var stream = service.AddStream(new MediaStreamConfig { Id = id, Name = "Machine 1", Auth = "support" });
stream.SetInit("video/mp4; codecs=\"avc1.64001F\"", ftypAndMoov);           // again when the format changes
stream.Push(moofAndMdat, isKey, mediaTime, duration);                       // returns the id
stream.SetState(MediaStreamStates.Live);

var d = stream.Download(lastId);                                            // d.Chunks, and d.LastId for the next call
```

`mediaTime` must follow directly after the previous chunk (use `EndTime`): browsers don't show anything after a hole until the next key frame. For pictures that only come when something changes, use a long `duration` with `isHeld`: the next may then begin at any time before the end. An `IMediaStreamSource` given to `AddStream` is started and stopped with the viewers.

### In a page

```html
<script defer src="../sw/core.js"></script>
<script defer src="../mediaStream/stream_player.js"></script>
<link rel="stylesheet" href="../mediaStream/stream_player.css">
```
```js
const p = new Sw.StreamPlayer(parent, { Id: id, Muted: true, OnState: p => console.log(p.State, p.StateText) });
```

## Key features

- **Passed through** when browsers can play the codec (H.264, HEVC, AV1, AAC ...): no quality loss and almost no cpu. Anything else (MJPEG, G.711 ...) is encoded to H.264 / AAC. HEVC doesn't play in every browser: set `"Video": "Encode"` when it has to
- **Continues by itself**: after a lost network, a restarted server, a camera that was gone or a decoder error. Short interruptions are filled from the buffer, long ones continue live
- **The delay follows the connection**: the player buffers as little as the line allows (60 ms - 2 s), and plays slightly faster to catch up. A viewer that is too slow skips to the latest key frame and never delays the others
- Works through proxies that buffer responses (found automatically, uses long polling then)

## Transport

Fragmented MP4 (CMAF style, one picture per fragment) in one long http response, played with Media Source Extensions. Same port, session, certificate and proxies as the rest of the site.

- MPEG-DASH uses the same media data, but the player polls a manifest for segments, which costs seconds. A manifest over the same chunks can be added for other players.
- WebRTC needs DTLS / SRTP / ICE, that .NET doesn't have, so it means a new dependency.

### `GET streams/<guid>`

| Query | |
|---|---|
| `e`, `l` | The epoch and last id the client has: continue after that |
| `i` | The index of the init data the client has |
| `v` | Id of the viewer: a new request replaces the old one |
| `m` | `poll`: end the response when data was sent. `leave`: the viewer is gone |

The response is a sequence of records, little endian:

| Offset | | |
|---|---|---|
| 0 | `"SW"` | |
| 2 | u8 | Type |
| 3 | u8 | Flags of media: 1 = key frame, 2 = doesn't follow on the previous, 4 = held: shown until the next begins, the duration is the longest time |
| 4 | u32 | Size of the data that follows the header |
| 8 | f64 | Id (init index, state) |
| 16 | f64 | Server time in ms |
| 24 | f64 | Media time in seconds |
| 32 | f64 | Duration in seconds |

| Type | | Data |
|---|---|---|
| 1 | Hello | Epoch, line feed, name |
| 2 | Init | u16 length of the mime type, mime type, init segment |
| 3 | Media | One fragment |
| 4 | State | Text |
| 5 | Ping | Every second |
| 6 | End | `next` (request again), `closed`, `auth`, `replaced` |

## Limitations and considerations

- Some cameras only accept one connection per stream: define every stream of a camera once (all viewers share it), and close other programs that show it.
- Browsers open 6 connections per host with HTTP/1.1, and a stream uses one: use HTTPS (HTTP/2) to show many cameras on one page.
- The http servers don't tell when a connection is lost, so a viewer that vanished is counted for up to `MaxResponseSeconds` (30).
- A new viewer starts at the latest key frame: with a passed through camera that has 10 seconds between them, it can be some seconds until the picture catches up. Set a key frame interval of 1 - 2 s in the camera.
- Audio with long packets (128 ms for G.711 in many cameras) delays the picture by about that much: `"Audio": "None"` if sound isn't needed.
- The address of a camera is never shown to viewers, or in logs and tables.
- A watched stream keeps the session of the user active.

## Folder layout

| Folder | |
|---|---|
| `Source/` | Reading cameras and files with ffmpeg, writing MP4 fragments |
| `Screen/` | Everything about screens that isn't specific to an operating system: when to capture, encoding and sending |
| `srcWeb/mediaStream/` | The player (`stream_player.js`), the page of a stream and the list |

## Relationships

- Uses [SysWeaver.Media.Video](../SysWeaver.Media.Video/README.md) (ffmpeg) and [SysWeaver.MicroService.Media](../SysWeaver.MicroService.Media/README.md) (controls)
- Example: `Examples/MediaStreamExample` in SysWeaver.Tests
