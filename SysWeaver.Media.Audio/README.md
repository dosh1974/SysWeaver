# SysWeaver.Media.Audio

[⬆ SysWeaver overview](../README.md)

> Audio file information (duration, format) and icons that picture the sound itself, made from an analysis of its samples, using NAudio.

| | |
|---|---|
| **Layer** | Media |
| **Kind** | Library |

## Purpose

Supply the audio part of `MediaInfo` in [SysWeaver.Media](../SysWeaver.Media/README.md): duration, a short format description and an icon, so audio files get meaningful thumbnails. The icon looks different for different kinds of sound: a techno track, an ambient piece, a traditional song, a bell strike and a whoosh each get their own look. Every sound gets its own picture.

## How it fits into SysWeaver

`MediaInfo` finds `SysWeaver.Media.AudioInfo.GetMediaInfo` in this assembly by reflection, so it only has to be deployed with the application. [SysWeaver.MicroService.Thumbnail](../SysWeaver.MicroService.Thumbnail/README.md) references it (it is always deployed with the thumbnail service) and sets `AudioInfo.Icons` from its `AudioIcons` parameter.

## Key features

- `AudioDecoder.ReadMono`: the samples of an mp3, m4a, aac or wma file in memory as a mono mix (Windows)
- Duration and a description such as "Stereo @ 44 100 Hz"
- Optional icon (`baseName + "_Icon.png"`, 24-bit PNG) of exactly the requested size; 16:9 (1280 x 720) looks the best, any size and aspect works (small icons are rendered larger and scaled down, with bolder details)
- Only the samples are used, never the tags or the file name (the same sound always gives the same picture)
- Two kinds of icon (`AudioInfo.Icons`, `AudioIcons`): `Art`, the default, pictures the sound as described below; `Waveform` is the classic waveform (colored by level over a faded reflection, an 8-bit PNG, transparent unless an image next to the audio file is found: `name.mp3.png`, `name.mp3.jpg`, `name.jpg` or `name.png`, scaled to fill as the background). The kind is stored with the cached info (`MediaInfo.IconKind`): when the setting changes, cached icons of the other kind are made again

### The analysis

[`AudioAnalysis`](AudioAnalysis.cs) decodes the sound once and runs a short time Fourier transform on the mid (L + R) and side (L - R) signals (about 46 ms windows, 3 to 12 ms hops; long files use a larger hop so there are at most 48 000 frames). Per frame it keeps:

- Loudness, peak, 36 log spaced bands (45 Hz to 16 kHz) and a 13 value cepstrum
- Spectral centroid, flatness and onset strength (all bands, the low bands, the high bands)
- How centered (mono) the voice band is, and the pitch of the dominant centered harmonic sound (subharmonic summation on the whitened mid minus side spectrum, harmonics from 150 Hz: the voice rather than the bass)

From those it computes the tempo (autocorrelation of the onset strength, with a beat phase), how clear the pulse is, the key (chroma against key profiles), attack and decay, and a 64 value descriptor (`DescriptorNames`).

[`AudioModels`](AudioModels.cs) turn the descriptor into probabilities with three logistic regressions (coefficients in [`AudioModels.Trained.cs`](AudioModels.Trained.cs), trained on 1 200 tagged songs and checked on 300 others):

| Probability | Held out accuracy |
|---|---|
| `PVocal`: vocals rather than instrumental | 98.7 % |
| `PFemale`: a female rather than a male voice | 93.5 % |
| `PModern`: modern production rather than traditional / acoustic | 93.7 % |

### The picture

[`AudioArt`](AudioArt.cs) maps the analysis to visual values (energy, rhythm, smoothness, percussiveness, noisiness, brightness, tonality, the probabilities) and picks one of these styles:

| Style | Picked for | Shows |
|---|---|---|
| `NeonBars` | Rhythmic modern instrumental music, DJ mixes and live sets | Glowing bars on the beat grid (beats per bar from the tempo) on a dim perspective floor with short reflections; bar heights follow the loudness relative to the rest of the song, so builds, drops and breaks show. Segmented bars or solid pills |
| `Pixels` | Percussive electronic music | An LED dot matrix level meter over time (bass at the bottom), each LED as bright as its band, the peak LED hot. Round or square LEDs |
| `Halo` | A strong beat under a voice | The loudness as spokes around a ring, time clockwise from a mark at 12 o'clock; the voice as an inner ring, larger for a higher voice, gently following the melody. Spokes or LED dots |
| `Silhouette` | Energetic modern songs with vocals | The loudness over time (relative to the song's own dynamics) as a mirrored shape colored by its spectrum (bass in the middle, treble at the rim), darker at the core: flowing for smooth music, jagged for percussive music, a fine comb for very percussive songs |
| `Flow` | Melodic songs, traditional vocals and calm modern ballads | Six frequency ranges as stacked streams (treble on top), their thickness the band level, the outline the loudness: one body for traditional songs, separate ribbons for modern ones |
| `Aurora` | Smooth, calm music | Aurora curtains in cool colors (green, teal, blue, violet, pink) over a starry sky: a bright hem with translucent rays above it, taller and brighter where the music is louder, hills from the bass |
| `Ridges` | Traditional and acoustic instrumental music | Stacked ridge lines in perspective, one per frequency range (treble at the back, bass at the front); fewer, smoother lines in small images, optionally a soft fill |
| `Constellation` | Sparse, plucked music | The onsets as stars, placed by brightness and linked into constellations (never for sound effects) |
| `Spectrogram` | Sound effects: short sounds, or up to about two minutes without a rhythm or a voice (impulsive and mostly silent material such as a series of shots counts as a sound effect) | A glowing log frequency spectrogram (the noise floor removed, a per file gain, silence trimmed and gated, lasting partials as thin lines) over the waveform with tiny frequency (100 Hz, 1 kHz, 10 kHz) and time ticks; under 128 pixels only the spectrogram. A bell gives long horizontal partials, a whoosh a soft cloud, a zap a falling line, a click a short stripe, a loop a regular pulse |

All styles share one dark family: the same near black background on every image with a faint glow of the hue, no bright or light backgrounds, fixed lightness and chroma. The hues come from a curated wheel (15, 40, 165, 195, 230, 262, 295, 330 in OkLch: no olive, yellow or amber): for music the mood picks the hue (calm and minor cool, energetic and major warm) and the key moves it a step, with an accent hue that is a neighbour for traditional music and further away for modern music; for sound effects the brightness of the sound picks it (low sounds cool, bright sounds warm). Songs with vocals get a light neutral voice line in its own band above the picture (never crossing it): it sits higher in the band for a higher (female) voice, follows the melody over the voice's own range, is lit where there is singing, dimmed over short pauses and absent over long instrumental parts. A seed from the descriptor adds small variations (bar width and shape, LED shape, the hue), so similar songs still look different.

## Key components

- [`AudioInfo`](AudioInfo.cs): `GetAudioInfo` / `GetMediaInfo` (the method `MediaInfo` looks for), `Icons` (the kind of icon); the waveform icon is in [`AudioInfo.Waveform.cs`](AudioInfo.Waveform.cs)
- [`AudioAnalysis`](AudioAnalysis.cs): `FromFile` / `Analyze`, the per frame timelines, the descriptor and the probabilities
- [`AudioModels`](AudioModels.cs): the logistic regression models
- [`AudioArt`](AudioArt.cs): `RenderRgb` (optionally in a given style), `PickStyle`, `Describe` (the visual values, for tuning). The software renderer is split over `AudioArt.Img.cs` (HDR image, coverage mask, blur, tone mapping), `AudioArt.Look.cs` (visual values, style, palette, per column aggregation), `AudioArt.Painter.cs` and `AudioArt.Painter.Extra.cs` (the styles)
- [`AudioFft`](AudioFft.cs): the radix-2 FFT (two real signals per transform)

## Limitations and considerations

- NAudio's format support is strongest on Windows
- The whole file is decoded when an icon is requested (about 1 to 2 seconds for a 4 minute song, the picture takes another 0.1 to 0.5 seconds); memory use doesn't grow with the length of the file
- The models were trained on one library of mostly AI generated songs in many languages, so expect lower accuracy on very different material; sounds far outside of it (ex: short sound effects) have their descriptor values clamped, and vocals are ignored for sounds under about 14 seconds
- Exceptions (unreadable files) are not caught here (`MediaInfo` catches them)

## Relationships

- **Project:** [`SysWeaver.Media.Audio.csproj`](SysWeaver.Media.Audio.csproj)
- **Builds on:** [SysWeaver.Media](../SysWeaver.Media/README.md)
- **Third-party:** NAudio, Magick.NET (through SysWeaver.Media, to write the png)
- **Developed with:** `Tests\AudioArtTest` in SysWeaver.Temp (descriptor extraction, model training, contact sheets)
