# SysWeaver.AI.ComfyUi srcWeb

[⬆ SysWeaver.AI.ComfyUi](../README.md)

> The web page of the ComfyUI library, compressed into `web/` by the `EmbedLocal` target and served by the static data module at `comfyui/`.

| Item | Description |
|---|---|
| [`comfyui/caps.html`](comfyui/caps.html), [`caps.js`](comfyui/caps.js), [`caps.css`](comfyui/caps.css) | The capabilities of a workflow (`caps.html?<workflow>`, the *Edit* action of the ComfyUI workflows table): the card *Capabilities* (every value that is used, where it comes from, the embedded value after a value an override changed), the card *Override* for admins (the object editor of `ComfyWorkflowCaps` without `Workflow`; *Save override*, *Remove override* (asks first), *Use embedded values*; unsaved changes ask before leaving) and the header action *Download config* (`Api/comfyui/DownloadWorkflowCaps`, a download named `<workflow>.json`) |
