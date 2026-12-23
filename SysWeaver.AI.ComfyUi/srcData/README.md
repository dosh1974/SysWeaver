# SysWeaver.AI.ComfyUi srcData

[⬆ SysWeaver.AI.ComfyUi](../README.md)

> The capabilities of the ComfyUI workflows, embedded in the assembly: what each workflow can do, checked before a task runs.

## Purpose

`Workflows/<workflow>.json` describes one workflow of the task methods (the workflow name is the `Workflow` value, else the file name). The `EmbedLocal` target of [`SysWeaver.AI.ComfyUi.csproj`](../SysWeaver.AI.ComfyUi.csproj) compresses the files into `data/` (`Compress.exe -Methods br .\srcData\*+ .\data`) and embeds them; `ComfyWorkflowCapsStore` reads every `SysWeaver.AI.data.Workflows.*.json.br` at start. An admin can override a workflow (`Api/comfyui/SetWorkflowCapsOverride`, the *Edit* action of the workflows table); *Download config* (`Api/comfyui/DownloadWorkflowCaps`) gives the json of the capabilities that are used, in this format, to embed it here.

## Format (`ComfyWorkflowCaps`, every value optional; 0 is not limited)

```json
{
  "Workflow": "video_ltx2_5_t2v",
  "MaxDuration": 20,
  "MinWidth": 256,
  "MinHeight": 256,
  "MaxWidth": 1920,
  "MaxHeight": 1920,
  "MaxPixels": 2088960,
  "Multiple": 32,
  "MaxAspect": 3,
  "Sizes": [ "1280x704", "1920x1088" ],
  "TrueTransparency": false,
  "Notes": "A 10 second clip takes about 5 minutes at 1280x704."
}
```

| Value | Applies to | Meaning |
|---|---|---|
| `MaxDuration` | audio, video | The longest result in seconds; a longer `Duration` is refused |
| `MinWidth`, `MinHeight`, `MaxWidth`, `MaxHeight` | image, video | The size limits in pixels; a size outside them is refused |
| `MaxPixels` | image, video | The most pixels (width x height) |
| `Multiple` | image, video | The width and height are rounded to it (0: the multiple found in the workflow) |
| `MaxAspect` | image, video | The largest aspect ratio (long side / short side) |
| `Sizes` | image, video | The sizes the model is made for (a hint, other sizes within the limits are allowed) |
| `TrueTransparency` | image, video | The model makes an alpha channel; a transparent request is refused when false and the workflow has no `Transparent` parameter |
| `Notes` | all | Notes for the caller (an AI reads them with `GetWorkflow`) |

## Items

| Item | Description |
|---|---|
| `Workflows/image_*.json` | Flux 2, Ideogram 4.6, Krea 2 (256 - 2048 px, 4 MP, multiple of 16) and Qwen-Image 2.1 text to image and edit (256 - 2560 px, 3.7 MP, true transparency) |
| `Workflows/video_ltx2_5_*.json`, `Reference_image_to_video_ltx_2.5.json` | LTX 2.5 text / image to video: at most 20 s, 256 - 1920 px, 1920x1088 pixels, multiple of 32 |
| `Workflows/audio_stable_audio_3_medium_*.json` | Stable Audio 3 medium music and sound effects: at most 190 s |
| `Workflows/yue2_full.json` | YuE songs: at most 360 s (Duration is a maximum, the song ends with the lyrics) |
| `Workflows/unlimited_svg_image_to_svg.json` | Unlimited-SVG image to svg: notes about the settings (no limits) |
| `Workflows/AUK_text2speech.json`, `omnivoice-*.json` | Speech: the length follows the text (no limit) |

The values are starting points for the models; an override changes them without a new build.
