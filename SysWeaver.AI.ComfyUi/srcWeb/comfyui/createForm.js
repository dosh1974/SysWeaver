/**
 * @file createForm.js - the form of the Create page (create.html): the inputs of one ComfyUI workflow.
 * Classic script loaded with `<script defer>` after ../sw/core.js and ../sw/ui.js, before create.js.
 *
 * `ComfyCreateForm` builds the controls that the workflow supports (ComfyCreateWorkflow.Parameters) from its task type and its
 * capabilities (Caps: the sizes, the longest duration):
 *  - the common inputs: reference files, prompt, lyrics, voice, size, duration, transparency, the details of a 3D model or an svg;
 *  - *Advanced* (collapsed, with the number of changed values): negative prompt, prompt enhancement, steps, seed and the rare ones,
 *    last the choice of the server (a control of the page, it isn't a value of the form).
 * Numbers are Sw.NumberBox controls with presets, texts have a menu of examples (comfyCreateTextMenu).
 *
 * The values are a plain object with the member names of ComfyCreateRequest; a member that is missing has its default
 * (ComfyCreateForm.Defaults). Files are `{ Name, Mime, Blob }` (null: an empty slot).
 *
 * Storage: `SysWeaver.ComfyCreate.Background` = the background behind the chosen images, `SysWeaver.ComfyCreate.ImageHeight` = the height
 * of the image areas in pixels (the bar below them).
 *
 * Globals defined: `ComfyCreateForm`, `comfyCreateTypes`, `comfyCreateClock`, `comfyCreateResizer`.
 */

(() => {
    "use strict";

    const Sw = window.Sw;
    const el = Sw.el;

    /** The most bytes of all reference files together (they are sent as base64 in a request of at most 64 MB) */
    const MaxFileBytes = 45 * 1024 * 1024;

    /** The largest seed */
    const MaxSeed = 2147483647;

    /** The tasks (ComfyTaskTypes), by number as sent by the server */
    const TaskNames = ["TextToImage", "ImagesToImage", "TextToVideo", "ImagesToVideo", "TextToMusic", "TextToSpeech", "TextToSound", "ImagesTo3D", "ImageToSvg"];

    /** @type {?Object<string, object>} The task texts (made on first use: translated texts need the core) */
    let types = null;

    /**
     * The task types: name, icon and the texts of the form.
     * @returns {Object<string, {Name: string, Icon: string, Prompt: string, Hint: string, Ideas: Array<{Text: string, Value: string}>}>} By ComfyTaskTypes name.
     */
    function comfyCreateTypes() {
        if (types)
            return types;
        const image = _TF("Describe the image", "Label of the prompt of an AI that creates an image from a text");
        const video = _TF("Describe the video", "Label of the prompt of an AI that creates a video");
        types = {
            TextToImage: {
                Name: _TF("Text to image", "A kind of AI task: creates an image from a text"), Icon: "image", Prompt: image,
                Hint: _TF("The subject, the setting, the light and the style", "Placeholder of the prompt of an AI that creates an image: what to write"),
                Ideas: [
                    { Text: _TF("Photo", "Name of an example prompt for an image"), Value: "A red fox standing in fresh snow at sunrise, soft golden light, shallow depth of field, wildlife photography, 85 mm lens" },
                    { Text: _TF("Product shot", "Name of an example prompt for an image"), Value: "A matte black ceramic coffee cup on a light oak table, soft window light from the left, clean minimal background, commercial product photography" },
                    { Text: _TF("Illustration", "Name of an example prompt for an image"), Value: "A cozy bookshop on a rainy evening street, warm light in the windows, reflections on the wet cobblestones, detailed storybook illustration" },
                    { Text: _TF("Logo", "Name of an example prompt for an image"), Value: "A flat vector logo of a mountain inside a circle, two colors, bold simple shapes, centered on a plain white background" },
                    { Text: _TF("Landscape", "Name of an example prompt for an image"), Value: "A wide valley with a winding river below snowy peaks, morning mist, dramatic clouds, highly detailed landscape painting" },
                ],
            },
            ImagesToImage: {
                Name: _TF("Edit an image", "A kind of AI task: changes an image as described in a text"), Icon: "edit",
                Prompt: _TF("Describe the change", "Label of the prompt of an AI that edits an image"),
                Hint: _TF("What to change and what to keep", "Placeholder of the prompt of an AI that edits an image: what to write"),
                Ideas: [
                    { Text: _TF("New style", "Name of an example prompt for an image edit"), Value: "Make it a watercolor painting, keep the composition" },
                    { Text: _TF("New background", "Name of an example prompt for an image edit"), Value: "Replace the background with a sunny beach, keep the subject unchanged and match the light" },
                    { Text: _TF("Remove something", "Name of an example prompt for an image edit"), Value: "Remove the text and the people in the background, keep everything else unchanged" },
                    { Text: _TF("Night", "Name of an example prompt for an image edit"), Value: "Change the time of day to night, with street lights and lit windows, keep everything else unchanged" },
                ],
            },
            TextToVideo: {
                Name: _TF("Text to video", "A kind of AI task: creates a video from a text"), Icon: "play", Prompt: video,
                Hint: _TF("The scene, what happens, the camera and the sound", "Placeholder of the prompt of an AI that creates a video: what to write"),
                Ideas: [
                    { Text: _TF("Nature", "Name of an example prompt for a video"), Value: "A small paper boat drifts slowly across a calm lake at sunset, gentle ripples, the camera follows it from the side, soft water sounds" },
                    { Text: _TF("City", "Name of an example prompt for a video"), Value: "A slow drone shot over a city at night, traffic lights streaming along the avenues, light rain, distant traffic noise" },
                    { Text: _TF("Animal", "Name of an example prompt for a video"), Value: "A golden retriever puppy runs through tall grass towards the camera, slow motion, warm afternoon light, birds singing" },
                ],
            },
            ImagesToVideo: {
                Name: _TF("Image to video", "A kind of AI task: creates a video from an image"), Icon: "play",
                Prompt: _TF("Describe what happens", "Label of the prompt of an AI that makes a video from an image"),
                Hint: _TF("The movement, the camera and the sound", "Placeholder of the prompt of an AI that makes a video from an image: what to write"),
                Ideas: [
                    { Text: _TF("Slow zoom", "Name of an example prompt for a video made from an image"), Value: "The camera slowly pushes in, subtle natural movement in the scene, everything stays in focus" },
                    { Text: _TF("Portrait", "Name of an example prompt for a video made from an image"), Value: "The person blinks, smiles and slowly turns the head towards the camera, hair moving gently in the wind" },
                    { Text: _TF("Orbit", "Name of an example prompt for a video made from an image"), Value: "The camera orbits slowly around the subject, steady movement, the background shifts with natural parallax" },
                ],
            },
            TextToMusic: {
                Name: _TF("Text to music", "A kind of AI task: creates music from a description of the style"), Icon: "sliders",
                Prompt: _TF("Describe the music", "Label of the prompt of an AI that creates music"),
                Hint: _TF("Genre, mood, instruments and tempo", "Placeholder of the prompt of an AI that creates music: what to write"),
                Ideas: [
                    { Text: _TF("Synthwave", "Name of an example prompt for music (a music genre)"), Value: "Synthwave, retro 80s, driving bass, analog synths, gated drums, energetic, 110 BPM" },
                    { Text: _TF("Lo-fi", "Name of an example prompt for music (a music genre)"), Value: "Lo-fi hip hop, mellow electric piano, dusty drums, vinyl crackle, relaxed, 80 BPM" },
                    { Text: _TF("Cinematic", "Name of an example prompt for music"), Value: "Cinematic orchestral, slow building strings, french horns, deep percussion, epic and hopeful, 90 BPM" },
                    { Text: _TF("Acoustic pop", "Name of an example prompt for music (a music genre)"), Value: "Acoustic pop, warm fingerpicked guitar, soft female vocals, light percussion, uplifting, 100 BPM" },
                    { Text: _TF("Ambient", "Name of an example prompt for music (a music genre)"), Value: "Ambient, evolving pads, soft piano notes, wide reverb, calm and spacious, no drums" },
                ],
            },
            TextToSpeech: {
                Name: _TF("Text to speech", "A kind of AI task: reads a text aloud"), Icon: "chat",
                Prompt: _TF("Text to speak", "Label of the text that an AI voice reads aloud"),
                Hint: _TF("Write what the voice says", "Placeholder of the text that an AI voice reads aloud"),
                Ideas: [
                    { Text: _TF("Welcome", "Name of an example text for an AI voice"), Value: "Hello and welcome! It's great to have you here." },
                    { Text: _TF("Announcement", "Name of an example text for an AI voice"), Value: "Attention please. The next train to the city center departs from platform four in five minutes." },
                    { Text: _TF("Story", "Name of an example text for an AI voice"), Value: "Once upon a time, in a quiet village by the sea, there lived a clockmaker who could hear the time in people's voices." },
                ],
            },
            TextToSound: {
                Name: _TF("Text to sound", "A kind of AI task: creates a sound effect from a text"), Icon: "mic",
                Prompt: _TF("Describe the sound", "Label of the prompt of an AI that creates a sound effect"),
                Hint: _TF("The source, the action and the place", "Placeholder of the prompt of an AI that creates a sound effect: what to write"),
                Ideas: [
                    { Text: _TF("Door", "Name of an example prompt for a sound effect"), Value: "A heavy wooden door creaking open slowly in a stone hall" },
                    { Text: _TF("Rain", "Name of an example prompt for a sound effect"), Value: "Steady rain on a tin roof with distant thunder" },
                    { Text: _TF("Button click", "Name of an example prompt for a sound effect"), Value: "A short soft user interface click, clean, no reverb" },
                    { Text: _TF("Whoosh", "Name of an example prompt for a sound effect"), Value: "A fast cinematic whoosh passing from left to right" },
                ],
            },
            ImagesTo3D: {
                Name: _TF("Image to 3D model", "A kind of AI task: creates a 3D model from an image"), Icon: "puzzle",
                Prompt: _TF("Describe the model", "Label of the prompt of an AI that creates a 3D model from an image"), Hint: "", Ideas: [],
            },
            ImageToSvg: {
                Name: _TF("Image to SVG", "A kind of AI task: redraws an image as a vector (svg) image"), Icon: "logo",
                Prompt: _TF("Prompt", "Label of the prompt of an AI that redraws an image as a vector (svg) image"), Hint: "", Ideas: [],
            },
        };
        for (const n of TaskNames)
            types[n].Key = n;
        return types;
    }

    /** @returns {Array<object>} The task types in the order they are listed. */
    comfyCreateTypes.List = () => TaskNames.map(n => comfyCreateTypes()[n]);

    /**
     * The task type of a workflow.
     * @param {{Type: number|string}} workflow - The ComfyCreateWorkflow (an enum arrives as its number).
     * @returns {object} The type (a member of comfyCreateTypes()).
     */
    comfyCreateTypes.Of = workflow => comfyCreateTypes()[typeof workflow.Type === "number" ? TaskNames[workflow.Type] : workflow.Type] || comfyCreateTypes().TextToImage;

    /**
     * Seconds as a clock: "2:05".
     * @param {number} seconds - The seconds.
     * @returns {string} The text.
     */
    function comfyCreateClock(seconds) {
        const s = Math.max(0, Math.floor(seconds));
        return Math.floor(s / 60) + ":" + String(s % 60).padStart(2, "0");
    }

    /** @returns {boolean} True for the type names that make a video. */
    const isVideo = type => type === "TextToVideo" || type === "ImagesToVideo";

    /**
     * A menu button in the label row of a text box: examples that replace the text, or texts that are inserted at the caret.
     * @param {object} box - The Sw.TextBox (with a Label).
     * @param {{Text: string, Icon: string, Title: string, Items: Array<{Text: string, Value: string, Insert: string}>}} o - The button and the menu
     *   items: `Value` replaces the text, `Insert` goes in on a line of its own at the caret.
     */
    function comfyCreateTextMenu(box, o) {
        const label = box.E.querySelector(".sw-field-label");
        if (!label || !o.Items.length)
            return;
        /** Change the text as the user's edit (the undo of the browser takes it back) */
        const edit = (text, all) => {
            const input = box.Input;
            input.focus();
            if (all)
                input.select();
            if (!document.execCommand("insertText", false, text)) {
                input.setRangeText(text, input.selectionStart, input.selectionEnd, "end");
                input.dispatchEvent(new Event("input", { bubbles: true }));
            }
            box.Commit();
        };
        const button = new Sw.Button({
            Text: o.Text, Icon: o.Icon, Kind: "ghost", Small: true, Title: o.Title,
            Menu: () => o.Items.map(x => ({
                Text: x.Text, Desc: x.Value, Checked: x.Value !== undefined ? x.Value === box.Get() : undefined, Radio: x.Value !== undefined,
                OnClick: () => {
                    if (x.Insert === undefined) {
                        edit(x.Value, true);
                        return;
                    }
                    const before = box.Input.value.substring(0, box.Input.selectionStart);
                    edit((before && !before.endsWith("\n") ? "\n" : "") + x.Insert + "\n", false);
                },
            })),
            MenuOptions: { Class: "comfy-create-examples" },
        });
        const row = el("div.comfy-create-labelrow");
        label.before(row);
        row.append(label, button.E);
    }

    /**
     * A bar below an element that changes its height: drag, the arrow keys (Shift: bigger steps), Home / End, and Enter or a double click
     * for the default height. (Sw.Split shares a fixed space between two panes; this one changes the height of the page.)
     * The height is the css variable `Name` of `Host` and is kept in the local storage.
     * @param {{Host: Element, Target: Element, Name: string, Key: string, Label: string, Min: number}} o - `Target` is the element whose height
     *   is measured, `Label` the accessible name of the bar, `Min` the least height in pixels.
     * @returns {Element} The bar.
     */
    function comfyCreateResizer(o) {
        /** At most what leaves the bar in view */
        const most = () => Math.max(o.Min, Math.round(window.innerHeight * 0.85));
        const bar = el("div.comfy-create-resizer", {
            tabIndex: 0, title: _TF("Drag to change the height, double-click for the default height", "Tool tip of the bar below an image that changes its height"),
            attrs: { role: "separator", "aria-orientation": "horizontal", "aria-label": o.Label, "aria-valuemin": String(o.Min) },
        });
        /** @param {?number} height - Pixels, null for the default. */
        const set = height => {
            if (height === null)
                o.Host.style.removeProperty(o.Name);
            else
                o.Host.style.setProperty(o.Name, Math.round(Math.min(most(), Math.max(o.Min, height))) + "px");
            report();
        };
        const report = () => {
            bar.setAttribute("aria-valuemax", String(most()));
            bar.setAttribute("aria-valuenow", String(Math.round(o.Target.offsetHeight)));
        };
        const store = () => Sw.Storage.Local.Set(o.Key, o.Host.style.getPropertyValue(o.Name));
        const reset = () => {
            set(null);
            store();
        };
        Sw.Drag(bar, {
            Threshold: 0,
            OnStart: (ev, state) => {
                state.Data = o.Target.offsetHeight;
            },
            OnMove: (ev, state) => set(state.Data + state.DY),
            OnEnd: store,
        });
        bar.addEventListener("dblclick", reset);
        bar.addEventListener("keydown", ev => {
            const step = ev.shiftKey ? 80 : 16;
            const heights = { ArrowUp: () => o.Target.offsetHeight - step, ArrowDown: () => o.Target.offsetHeight + step, Home: () => o.Min, End: most, Enter: () => null };
            if (!heights[ev.key] || ev.ctrlKey || ev.altKey || ev.metaKey)
                return;
            ev.preventDefault();
            set(heights[ev.key]());
            store();
        });
        bar.addEventListener("focus", report);
        const saved = parseFloat(Sw.Storage.Local.Get(o.Key, ""));
        if (saved > 0)
            set(saved);
        return bar;
    }

    const BackgroundKey = "SysWeaver.ComfyCreate.Background";

    /**
     * The backgrounds that a transparent image can be shown on (the values of `data-background`, create.css).
     * @returns {Array<{Value: string, Text: string}>} The first one is the default.
     */
    const backgrounds = () => [
        { Value: "theme", Text: _TF("Transparent", "Background behind a transparent image: the background of the page") },
        { Value: "black", Text: _TF("Black", "Background behind a transparent image") },
        { Value: "white", Text: _TF("White", "Background behind a transparent image") },
        { Value: "gray", Text: _TF("Gray", "Background behind a transparent image") },
        { Value: "light", Text: _TF("Light checkerboard", "Background behind a transparent image") },
        { Value: "dark", Text: _TF("Dark checkerboard", "Background behind a transparent image") },
    ];

    /** @returns {string} The chosen background. */
    function background() {
        const v = Sw.Storage.Local.Get(BackgroundKey, "");
        return backgrounds().some(x => x.Value === v) ? v : "theme";
    }

    /**
     * One reference file: a drop area that opens the file dialog, with a preview of the chosen file.
     */
    class FileSlot {
        /**
         * @param {{Label: string, Audio: boolean, Required: boolean, OnChange: function(), OnBackground: function(string)}} o - The options.
         *   `OnBackground(value)`: another background was chosen (for all images of the form).
         */
        constructor(o) {
            const t = this;
            t.O = o;
            /** @type {?{Name: string, Mime: string, Blob: Blob}} The file */
            t.File = null;
            t.Url = null;
            t.Picker = el("input", { type: "file", hidden: true, attrs: { accept: o.Audio ? "audio/*" : "image/*", tabindex: "-1", "aria-hidden": "true" } });
            t.Picker.addEventListener("change", () => {
                t.Take(t.Picker.files[0]);
                t.Picker.value = "";
            });
            t.Drop = new Sw.Button({ Class: "comfy-create-drop", Title: o.Audio ? _TF("Choose a sound file, or drop it here", "Tool tip of the button that selects a sound file for an AI") : _TF("Choose an image, or drop or paste it here", "Tool tip of the button that selects an image for an AI"), AriaLabel: o.Label, OnClick: () => t.Picker.click() });
            t.Preview = el("div.comfy-create-preview");
            t.Info = el("div.comfy-create-fileinfo.sw-selectable");
            t.Clear = new Sw.Button({
                Icon: "close", Kind: "ghost", Small: true, Title: _T("Remove {0}", o.Label, "Tool tip of the button that removes a chosen file.{0} is the label of the file, ex: 'Image'"),
                OnClick: () => t.Remove(),
            });
            t.MenuButton = new Sw.Button({
                Icon: "kebab", Kind: "ghost", Small: true, Title: _T("More actions for {0}", o.Label, "Tool tip of the button that shows the menu of a chosen file.{0} is the label of the file, ex: 'Image'"), Menu: () => t.MenuItems(),
            });
            Sw.Menu.Context(t.Drop.E, () => t.MenuItems());
            t.ErrorE = el("div.sw-text-error", { attrs: { role: "alert" } });
            t.ErrorE.hidden = true;
            t.E = el("div.sw-field.comfy-create-file", null, el("div.sw-field-label", { text: o.Label }), t.Picker, t.Drop.E,
                el("div.comfy-create-filerow", null, t.Info, el("div.comfy-create-filetools", null, t.MenuButton.E, t.Clear.E)), t.ErrorE);
            for (const n of ["dragenter", "dragover"])
                t.E.addEventListener(n, ev => {
                    ev.preventDefault();
                    t.E.classList.add("is-over");
                });
            for (const n of ["dragleave", "drop"])
                t.E.addEventListener(n, () => t.E.classList.remove("is-over"));
            t.E.addEventListener("drop", ev => {
                ev.preventDefault();
                if (ev.dataTransfer && ev.dataTransfer.files.length)
                    t.Take(ev.dataTransfer.files[0]);
            });
            t.Render();
        }

        /** Remove the file, by the user. */
        Remove() {
            this.Set(null);
            this.O.OnChange();
        }

        /** @returns {Array<object|string>} The menu of the file (Sw.Menu). */
        MenuItems() {
            const t = this;
            const items = [{
                Text: _TF("Load...", "Menu item that opens the file dialog to choose the file that an AI uses"), Icon: "folder", OnClick: () => t.Picker.click(),
                Title: t.O.Audio ? _TF("Choose a sound file", "Error when a file that isn't a sound was chosen for an AI") : _TF("Choose an image", "Error when a file that isn't an image was chosen for an AI"),
            }];
            if (t.File)
                items.push({ Text: _TF("Download", "Text of the button that saves a created file"), Icon: "download", Title: _T("Save {0}", t.File.Name, "Tool tip of the menu item that saves a chosen file.{0} is the file name"), OnClick: () => Sw.Net.Download(t.Url, t.File.Name) });
            if (!t.O.Audio) {
                const current = background();
                items.push("-", {
                    Text: _TF("Background", "Menu item with the backgrounds that a transparent image can be shown on"), Icon: "layers",
                    Items: backgrounds().map(x => ({ Text: x.Text, Radio: true, Checked: x.Value === current, OnClick: () => t.O.OnBackground(x.Value) })),
                });
            }
            if (t.File)
                items.push("-", { Text: _TF("Remove", "Menu item that removes a chosen file"), Icon: "close", Title: _T("Remove {0}", t.O.Label, "Tool tip of the button that removes a chosen file.{0} is the label of the file, ex: 'Image'"), OnClick: () => t.Remove() });
            return items;
        }

        /**
         * Use a file that the user chose, dropped or pasted.
         * @param {?File} file - The file.
         * @returns {boolean} True when it can be used.
         */
        Take(file) {
            const t = this;
            if (!file)
                return false;
            if (!(file.type || "").startsWith(t.O.Audio ? "audio/" : "image/")) {
                t.SetError(t.O.Audio ? _TF("Choose a sound file", "Error when a file that isn't a sound was chosen for an AI") : _TF("Choose an image", "Error when a file that isn't an image was chosen for an AI"));
                return false;
            }
            t.Set({ Name: file.name || (t.O.Audio ? "sound" : "image.png"), Mime: file.type, Blob: file });
            t.O.OnChange();
            return true;
        }

        /** @param {?object} file - The file, null for none. */
        Set(file) {
            this.File = file || null;
            this.SetError(null);
            this.Render();
        }

        /** @param {?string} text - The error, null clears it. */
        SetError(text) {
            this.ErrorE.textContent = text || "";
            this.ErrorE.hidden = !text;
            this.E.classList.toggle("sw-invalid", !!text);
        }

        /** Show the file, or how to choose one. */
        Render() {
            const t = this;
            t.Dispose();
            const f = t.File;
            t.E.classList.toggle("has-file", !!f);
            t.Info.textContent = f ? f.Name + " · " + Sw.Format.Bytes(f.Blob.size) : "";
            t.Clear.E.closest(".comfy-create-filerow").hidden = !f;
            const audio = t.O.Audio;
            if (f)
                t.Url = URL.createObjectURL(f.Blob);
            if (f && !audio) {
                const image = Sw.CreateImg({ ShowError: true });
                image.alt = "";
                image.src = t.Url;
                t.Preview.replaceChildren(image);
            }
            else
                t.Preview.replaceChildren(Sw.Icon(f ? "check" : (audio ? "mic" : "image")), el("span", {
                    text: f ? _TF("Choose another file", "Text of the button that replaces the chosen sound file") : (audio ? _TF("Choose or drop a sound file", "Text of the area where a sound file is chosen") : _TF("Choose, drop or paste an image", "Text of the area where an image is chosen")),
                }));
            t.Drop.E.replaceChildren(t.Preview);
        }

        /** Free the preview. */
        Dispose() {
            if (this.Url)
                URL.revokeObjectURL(this.Url);
            this.Url = null;
        }
    }

    /**
     * A size as a choice: "Landscape 16:9 · 1280 × 720".
     * @param {number} w - Width.
     * @param {number} h - Height.
     * @returns {{Value: string, Text: string}} The Sw.Select item.
     */
    function sizeItem(w, h) {
        const ratio = Math.max(w, h) / Math.min(w, h);
        //  The nearest common name (models round the sizes to multiples of 16 or 32)
        const known = [[1, "1:1"], [5 / 4, "5:4"], [4 / 3, "4:3"], [3 / 2, "3:2"], [16 / 9, "16:9"], [2, "2:1"], [21 / 9, "21:9"]].reduce((a, b) => Math.abs(b[0] - ratio) < Math.abs(a[0] - ratio) ? b : a);
        const name = w === h ? _TF("Square", "Name of an image size with equal sides") : (w > h ? _TF("Landscape", "Name of an image size that is wider than high") : _TF("Portrait", "Name of an image size that is higher than wide"));
        const parts = known[1].split(":");
        const aspect = Math.abs(known[0] - ratio) > 0.06 ? "" : " " + (w >= h ? known[1] : parts[1] + ":" + parts[0]);
        return { Value: w + "x" + h, Text: name + aspect + " · " + w + " × " + h };
    }

    /**
     * The form of one workflow.
     */
    class ComfyCreateForm {
        /**
         * @param {object} workflow - The ComfyCreateWorkflow.
         * @param {object} values - The values (see the file description).
         * @param {{OnChange: function(object), LastSeed: function(): ?number, Server: ?object}} o - `OnChange(values)` after every edit, `LastSeed()` the seed of
         *   the shown result (a preset of the seed), `Server` the Sw.Select of the server (0: automatic), shown last in the Advanced part.
         */
        constructor(workflow, values, o) {
            const t = this;
            t.Workflow = workflow;
            t.O = o;
            t.Type = comfyCreateTypes.Of(workflow);
            t.Caps = workflow.Caps || {};
            t.Def = ComfyCreateForm.Defaults(workflow);
            const v = Object.assign({}, t.Def, values);
            /** @type {Array<{Key: string, Get: function(): *, Validate: function(): ?string, E: Element, Advanced: boolean}>} The inputs in the order they are shown */
            t.Inputs = [];
            t.Main = el("div.comfy-create-fields");
            t.More = el("div.comfy-create-fields");
            t.E = el("div.comfy-create-form", { dataset: { background: background() } });
            t.BuildMain(v);
            t.BuildAdvanced(v);
            if (o.Server)
                t.More.append(o.Server.E);
            t.E.append(t.Main);
            if (t.More.childElementCount) {
                t.Count = el("span.comfy-create-changed");
                const id = "comfy-create-advanced";
                t.More.id = id;
                t.Toggle = new Sw.Button({
                    Text: _TF("Advanced", "Text of the button that shows the rarely used settings of an AI"), Icon: "right", Kind: "ghost", Class: "comfy-create-more",
                    OnClick: () => t.ShowAdvanced(t.More.hidden),
                });
                t.Toggle.E.setAttribute("aria-controls", id);
                t.E.append(t.Toggle.E, t.More);
                t.ShowAdvanced(ComfyCreateForm.AdvancedOpen);
            }
            t.Changed(true);
        }

        /**
         * The default values of a workflow (what the form shows first).
         * @param {object} w - The ComfyCreateWorkflow.
         * @returns {object} The values.
         */
        static Defaults(w) {
            const type = comfyCreateTypes.Of(w).Key;
            const caps = w.Caps || {};
            const [width, height] = (ComfyCreateForm.Sizes(w)[0] || "0x0").split("x").map(Number);
            const most = caps.MaxDuration > 0 ? caps.MaxDuration : Infinity;
            const seconds = isVideo(type) ? 5 : (type === "TextToMusic" ? (w.Parameters.includes("Lyrics") ? 300 : 120) : (type === "TextToSound" ? 5 : 0));
            return {
                Prompt: "", NegativePrompt: w.NegativePrompt || "", Lyrics: "", Voice: "", EnhancePrompt: false, Transparent: false,
                Width: width, Height: height, Duration: Math.min(seconds, most), Seed: -1, Steps: 0, Files: [],
                TextureSize: 0, FaceCount: 0, RemoveBackground: true, Temperature: -1, MaxTokens: 0, CropToAspect: true,
            };
        }

        /**
         * The sizes that a workflow is made for.
         * @param {object} w - The ComfyCreateWorkflow.
         * @returns {string[]} "[width]x[height]", empty when the size can't be changed.
         */
        static Sizes(w) {
            if (!w.Parameters.includes("Width"))
                return [];
            const s = w.Caps && w.Caps.Sizes;
            return s && s.length ? s : ["1024x1024", "1280x720", "720x1280"];
        }

        /** @param {string} value - The background behind all images of the form (kept). */
        SetBackground(value) {
            Sw.Storage.Local.Set(BackgroundKey, value);
            this.E.dataset.background = value;
        }

        /** @returns {boolean} True when the workflow supports a parameter. */
        Has(name) {
            return this.Workflow.Parameters.includes(name);
        }

        /**
         * Add an input.
         * @param {string} key - The value name.
         * @param {object} control - The component (E, Get, optional Validate).
         * @param {boolean} [advanced] - In the Advanced part.
         * @returns {object} The component.
         */
        Add(key, control, advanced) {
            const t = this;
            t.Inputs.push({ Key: key, Get: () => control.Get(), Validate: () => control.Validate ? control.Validate() : null, E: control.E, Advanced: !!advanced });
            (advanced ? t.More : t.Main).append(control.E);
            return control;
        }

        /**
         * A number box where one value stands for the choice of the workflow ("Automatic").
         * @param {object} o - Sw.NumberBox options, `Auto` (the value) and `AutoText`.
         * @returns {object} The Sw.NumberBox.
         */
        Number(o) {
            const t = this;
            const { Auto, AutoText, Unit, ...opt } = o;
            /** The text of a value: "Automatic", else the plain number (it's edited as it is shown) with its unit */
            const text = v => v === Auto ? AutoText : String(v) + (Unit ? " " + Unit : "");
            return new Sw.NumberBox(Object.assign({
                Format: text, OnChange: () => t.Changed(),
                PresetsTitle: _T("Common values of {0}", o.Label, "Tool tip of the button that shows a menu of common values.{0} is the label of the value, ex: 'Duration'"),
            }, opt));
        }

        /** The inputs that are always shown. */
        BuildMain(v) {
            const t = this;
            const changed = () => t.Changed();
            const type = t.Type.Key;
            const count = t.Has("Files") ? Math.max(1, t.Workflow.FileCount) : 0;
            /** @type {FileSlot[]} The reference files */
            t.Slots = [];
            const audio = type === "TextToSpeech";
            for (let i = 0; i < count; ++i) {
                const name = audio ? _TF("Voice sample", "Label of a sound file with the voice that an AI copies") : (type === "ImagesToVideo" && count === 1 ? _TF("First image", "Label of the image that a video made by an AI starts with") : _TF("Image", "Label of an image that an AI uses"));
                const slot = new FileSlot({ Label: count > 1 ? name + " " + (i + 1) : name, Audio: audio, Required: i === 0 && !audio, OnChange: changed, OnBackground: x => t.SetBackground(x) });
                if (!audio)
                    slot.Drop.E.parentElement.append(comfyCreateResizer({
                        Host: t.E, Target: slot.Preview, Name: "--comfy-create-image-height", Key: "SysWeaver.ComfyCreate.ImageHeight", Min: 64,
                        Label: _T("Height of {0}", slot.O.Label, "Accessible name of the bar that changes the height of a chosen image.{0} is the label of the image, ex: 'Image'"),
                    }));
                slot.Set((v.Files || [])[i]);
                t.Slots.push(slot);
                t.Main.append(slot.E);
            }
            if (t.Has("Prompt")) {
                const box = t.Add("Prompt", new Sw.TextBox({
                    Label: t.Type.Prompt, Placeholder: t.Type.Hint, Multiline: true, Rows: 5, Value: v.Prompt, OnInput: changed, OnChange: changed,
                    Required: _TF("Write a text first", "Error when the prompt of an AI is empty"),
                }));
                t.Prompt = box;
                comfyCreateTextMenu(box, {
                    Text: _TF("Examples", "Text of the button that shows a menu of example prompts"), Icon: "sparkle",
                    Title: _TF("Start from an example text", "Tool tip of the button that shows a menu of example prompts"), Items: t.Type.Ideas,
                });
            }
            if (t.Has("Lyrics")) {
                const box = t.Add("Lyrics", new Sw.TextBox({
                    Label: _TF("Lyrics", "Label of the lyrics of a song"), Multiline: true, Rows: 7, Value: v.Lyrics, OnInput: changed, OnChange: changed,
                    Placeholder: _TF("Leave empty for the lyrics of the workflow", "Placeholder of the lyrics of a song that an AI makes"),
                }));
                comfyCreateTextMenu(box, {
                    Text: _TF("Add a part", "Text of the button that inserts a part of a song (verse, chorus ...) in the lyrics"), Icon: "plus",
                    Title: _TF("Insert the heading of a song part", "Tool tip of the button that inserts a part of a song (verse, chorus ...) in the lyrics"),
                    Items: ["intro", "verse", "chorus", "bridge", "outro"].map(x => ({ Text: "[" + x + "]", Insert: "[" + x + "]" })),
                });
            }
            if (t.Has("Voice")) {
                const box = t.Add("Voice", new Sw.TextBox({
                    Label: _TF("Voice", "Label of the description of a voice"), Value: v.Voice, OnInput: changed, OnChange: changed, Clear: true,
                    Placeholder: _TF("Automatic", "The choice that lets the AI workflow decide a value"),
                }));
                comfyCreateTextMenu(box, {
                    Text: _TF("Voices", "Text of the button that shows a menu of voices"), Icon: "users", Title: _TF("Choose a voice", "Tool tip of the button that shows a menu of voices"),
                    Items: [
                        { Text: _TF("Woman, British", "Name of a voice"), Value: "female, moderate pitch, british accent" },
                        { Text: _TF("Woman, American", "Name of a voice"), Value: "female, moderate pitch, american accent" },
                        { Text: _TF("Young woman", "Name of a voice"), Value: "female, young adult, high pitch" },
                        { Text: _TF("Man, British", "Name of a voice"), Value: "male, low pitch, british accent" },
                        { Text: _TF("Man, American", "Name of a voice"), Value: "male, moderate pitch, american accent" },
                        { Text: _TF("Older man", "Name of a voice"), Value: "male, elderly, low pitch" },
                    ],
                });
            }
            if (t.Has("Width"))
                t.BuildSize(v);
            if (t.Has("Duration"))
                t.BuildDuration(v);
            if (t.Has("Transparent"))
                t.Add("Transparent", new Sw.Toggle({ Label: _TF("Transparent background", "Label of the switch that makes the background of an image transparent"), Value: !!v.Transparent, OnChange: changed }));
            if (t.Has("Temperature"))
                t.Add("Temperature", t.Number({
                    Label: _TF("Kind of picture", "Label of the setting (temperature) that adapts a vector drawing AI to the picture"), Min: -1, Max: 2, Value: v.Temperature, Auto: -1,
                    AutoText: _TF("Automatic", "The choice that lets the AI workflow decide a value"),
                    Hint: _TF("Low for exact shapes, high for free drawing", "Help text of the setting (temperature, 0 - 2) that adapts a vector drawing AI to the picture"),
                    Presets: [
                        { Value: -1 },
                        { Value: 0, Text: _TF("Logo, icon or text", "A kind of picture"), Hint: "0" },
                        { Value: 0.3, Text: _TF("Diagram or chart", "A kind of picture"), Hint: Sw.Format.Number(0.3, 1) },
                        { Value: 0.6, Text: _TF("Photo or art", "A kind of picture"), Hint: Sw.Format.Number(0.6, 1) },
                    ],
                }));
            const automatic = _TF("Automatic", "The choice that lets the AI workflow decide a value");
            if (t.Has("TextureSize"))
                t.Add("TextureSize", t.Number({
                    Label: _TF("Texture size", "Label of the size of the textures of a 3D model"), Min: 0, Max: 16384, Value: v.TextureSize, Auto: 0, AutoText: automatic, Unit: "px",
                    Presets: [{ Value: 0 }, 1024, 2048, 4096],
                }));
            if (t.Has("FaceCount"))
                t.Add("FaceCount", t.Number({
                    Label: _TF("Faces", "Label of the number of faces (triangles) of a 3D model"), Min: 0, Max: 100000000, Value: v.FaceCount, Auto: 0, AutoText: automatic,
                    Presets: [
                        { Value: 0 },
                        { Value: 10000, Hint: _TF("Game, small", "The use of a 3D model with few faces") },
                        { Value: 50000, Hint: _TF("Game, large", "The use of a 3D model with a medium number of faces") },
                        { Value: 200000, Hint: _TF("Detailed", "The use of a 3D model with many faces") },
                        { Value: 500000, Hint: _TF("Very detailed", "The use of a 3D model with very many faces") },
                    ],
                }));
            if (t.Has("RemoveBackground"))
                t.Add("RemoveBackground", new Sw.Toggle({ Label: _TF("Remove the background", "Label of the switch that removes the background of an image before a 3D model is made from it"), Value: v.RemoveBackground !== false, OnChange: changed }));
        }

        /** The size: the sizes the workflow is made for, or a width and a height of its own. */
        BuildSize(v) {
            const t = this;
            const caps = t.Caps;
            const items = ComfyCreateForm.Sizes(t.Workflow).map(s => sizeItem(...s.split("x").map(Number)));
            //  A quick draft, when the workflow can make small images
            if (Math.max(caps.MinWidth || 0, caps.MinHeight || 0) <= 512 && !items.some(x => x.Value === "512x512"))
                items.push({ Value: "512x512", Text: _TF("Draft", "Name of a small image size that is fast to make") + " 1:1 · 512 × 512" });
            const custom = { Value: "", Text: _TF("Custom size", "The choice of an own width and height of an image") };
            const size = v.Width + "x" + v.Height;
            const listed = items.some(x => x.Value === size);
            /** The common widths and heights that the workflow supports */
            const presets = (min, max) => [256, 384, 512, 768, 1024, 1280, 1536, 1920, 2048, 2560].filter(x => x >= (min || 0) && x <= (max || 8192));
            const box = (label, value, min, max) => t.Number({
                Label: label, Min: min || 16, Max: max || 8192, Step: caps.Multiple || 16, Value: value || 1024, Unit: "px", Presets: presets(min, max),
                OnChange: () => {
                    check();
                    t.Changed();
                },
            });
            const w = box(_TF("Width", "Label of the width of an image"), v.Width, caps.MinWidth, caps.MaxWidth);
            const h = box(_TF("Height", "Label of the height of an image"), v.Height, caps.MinHeight, caps.MaxHeight);
            const error = el("div.sw-text-error.sw-reserve", { attrs: { role: "alert" } });
            /** @returns {?string} What is wrong with the own size, null when it's fine (the server checks the same). */
            const check = () => {
                let m = null;
                const a = w.Get(), b = h.Get();
                if (own.hidden)
                    m = null;
                else if (caps.MaxPixels > 0 && a * b > caps.MaxPixels)
                    m = _T("Too large: at most {0} megapixels", Sw.Format.Number(caps.MaxPixels / 1000000, 1), "Error when the width times the height of an image is too large.{0} is the largest number of megapixels");
                else if (caps.MaxAspect > 0 && Math.max(a, b) / Math.min(a, b) > caps.MaxAspect + 0.0001)
                    m = _T("Too narrow: one side can be at most {0} times the other", Sw.Format.Number(caps.MaxAspect, 1), "Error when an image is too wide or too high.{0} is the largest aspect ratio, ex: 3");
                error.textContent = m || "";
                error.hidden = !m;
                return m;
            };
            const swap = new Sw.Button({
                Icon: "replace", Kind: "ghost", Title: _TF("Swap the width and the height", "Tool tip of a button on a form with the size of an image"),
                OnClick: () => {
                    const a = w.Get();
                    w.Set(h.Get(), true);
                    h.Set(a, true);
                    check();
                    t.Changed();
                },
            });
            const own = el("div.comfy-create-own", null, el("div.comfy-create-size", null, w.E, swap.E, h.E), error);
            const select = new Sw.Select({
                Label: _TF("Size", "Label of the size of an image or a video"), Items: [...items, custom], Value: listed ? size : "",
                OnChange: s => {
                    own.hidden = !!s;
                    if (s) {
                        const [a, b] = s.split("x").map(Number);
                        w.Set(a, true);
                        h.Set(b, true);
                    }
                    check();
                    t.Changed();
                },
            });
            own.hidden = listed;
            const e = el("div.comfy-create-sizefield", null, select.E, own);
            t.Main.append(e);
            /** The value of one side */
            const side = (s, i, b) => s ? Number(s.split("x")[i]) : b.Get();
            t.Inputs.push(
                { Key: "Width", Get: () => side(select.Get(), 0, w), Validate: check, E: e },
                { Key: "Height", Get: () => side(select.Get(), 1, h), Validate: () => null, E: e });
            check();
        }

        /** The duration, with the common ones of the task. */
        BuildDuration(v) {
            const t = this;
            const type = t.Type.Key;
            const most = t.Caps.MaxDuration > 0 ? t.Caps.MaxDuration : 3600;
            const list = isVideo(type) ? [2, 3, 5, 8, 10, 15, 20, 30] : (type === "TextToMusic" ? [15, 30, 60, 90, 120, 180, 240, 300, 360] : (type === "TextToSpeech" ? [5, 10, 20, 30, 60] : [1, 2, 3, 5, 10, 20, 30]));
            t.Add("Duration", t.Number({
                Label: _TF("Duration", "Label of the length of a video or a sound"), Min: 0, Max: most, Value: Math.min(v.Duration, most), Auto: 0,
                AutoText: _TF("Automatic", "The choice that lets the AI workflow decide a value"), Unit: _TF("s", "Short unit for seconds, after a number"),
                Hint: t.Caps.MaxDuration > 0 ? _T("At most {0} seconds", Sw.Format.Number(most, 0), "Help text of the duration of a video or a sound.{0} is the longest duration in seconds") : undefined,
                Presets: [{ Value: 0 }, ...list.filter(x => x <= most).map(x => x >= 60 ? { Value: x, Hint: comfyCreateClock(x) } : x)],
            }));
        }

        /** The rarely used inputs. */
        BuildAdvanced(v) {
            const t = this;
            const changed = () => t.Changed();
            const byWorkflow = _TF("Automatic", "The choice that lets the AI workflow decide a value");
            if (t.Has("EnhancePrompt"))
                t.Add("EnhancePrompt", new Sw.Toggle({
                    Label: _TF("Improve my text", "Label of the switch that lets an AI rewrite and extend the prompt"), Value: !!v.EnhancePrompt, OnChange: changed,
                    Title: _TF("Lets the workflow rewrite and extend the text before it's used", "Tool tip of the switch that lets an AI rewrite and extend the prompt"),
                }), true);
            if (t.Has("NegativePrompt"))
                t.Add("NegativePrompt", new Sw.TextBox({
                    Label: _TF("Avoid", "Label of the negative prompt: what an AI should leave out"), Multiline: true, Rows: 3, Value: v.NegativePrompt, OnInput: changed, OnChange: changed,
                    Hint: _TF("What the result shouldn't have (the negative prompt)", "Help text of the negative prompt of an AI"),
                }), true);
            if (t.Has("Steps"))
                t.Add("Steps", t.Number({
                    Label: _TF("Steps", "Label of the number of iterations of an AI"), Min: 0, Max: 200, Value: v.Steps, Auto: 0, AutoText: byWorkflow,
                    Hint: _TF("More steps take longer and can add detail", "Help text of the number of iterations of an AI"),
                    Presets: [{ Value: 0 }, 4, 8, 12, 20, 30, 50],
                }), true);
            if (t.Has("MaxTokens"))
                t.Add("MaxTokens", t.Number({
                    Label: _TF("Longest drawing", "Label of the most tokens an AI writes for a vector image"), Min: 0, Max: 1000000, Value: v.MaxTokens, Auto: 0, AutoText: byWorkflow,
                    Unit: _TF("tokens", "Unit after a number: the tokens (pieces of text) that an AI writes"), Presets: [{ Value: 0 }, 4096, 8192, 16384, 32768],
                }), true);
            if (t.Has("CropToAspect"))
                t.Add("CropToAspect", new Sw.Toggle({ Label: _TF("Keep the shape of the picture", "Label of the switch that gives a vector image the aspect ratio of the picture (off: a square)"), Value: v.CropToAspect !== false, OnChange: changed }), true);
            if (t.Has("Seed")) {
                const box = t.Number({
                    Label: _TF("Seed", "Label of the random seed of an AI"), Min: -1, Max: MaxSeed, Value: v.Seed, Auto: -1, AutoText: _TF("Random", "The choice of a new random seed every time"),
                    Hint: _TF("The same seed and settings give the same result", "Help text of the random seed of an AI"),
                    Presets: [{ Value: -1 }],
                });
                //  The menu reads the presets when it opens: the seed of the shown result is one of them
                box.PresetItems = () => {
                    const last = t.O.LastSeed();
                    const item = (value, text, hint) => ({ Text: text, Hint: hint, Radio: true, Checked: box.Get() === value, OnClick: () => box.Set(value) });
                    return [
                        item(-1, _TF("Random", "The choice of a new random seed every time")),
                        ...(last ? [item(last, _TF("Seed of the shown result", "The choice of the random seed that made the shown result"), String(last))] : []),
                        item(42, "42"),
                    ];
                };
                t.SeedBox = t.Add("Seed", box, true);
            }
        }

        /**
         * Show or hide the Advanced part (kept for the next form).
         * @param {boolean} show - Show it.
         */
        ShowAdvanced(show) {
            const t = this;
            ComfyCreateForm.AdvancedOpen = !!show;
            t.More.hidden = !show;
            //  (a new icon replaces the content of the button)
            t.Toggle.SetIcon(show ? "down" : "right");
            t.Toggle.E.append(t.Count);
            t.Toggle.E.setAttribute("aria-expanded", show ? "true" : "false");
        }

        /**
         * A value changed: count the advanced ones that differ from their default and tell the page.
         * @param {boolean} [silent] - Only count.
         */
        Changed(silent) {
            const t = this;
            const v = t.Get();
            if (t.Count) {
                const server = t.O.Server;
                const n = t.Inputs.filter(x => x.Advanced && v[x.Key] !== t.Def[x.Key]).length + (server && !server.E.hidden && server.Get() ? 1 : 0);
                //  (the server is hidden when there is no choice, it may be the only one)
                t.Toggle.E.hidden = [...t.More.children].every(x => x.hidden);
                t.Count.textContent = n ? _T("{0} changed", n, "The number of settings that aren't the default.{0} is the number") : "";
            }
            if (!silent)
                t.O.OnChange(v);
        }

        /** @returns {object} The values of the inputs (only those the workflow has). */
        Get() {
            const v = {};
            for (const x of this.Inputs)
                v[x.Key] = x.Get();
            if (this.Slots.length)
                v.Files = this.Slots.map(s => s.File);
            return v;
        }

        /**
         * Check all inputs and show what is wrong, the first bad one gets the focus.
         * @returns {boolean} True when the workflow can run.
         */
        Validate() {
            const t = this;
            let bad = null;
            let bytes = 0;
            for (const s of t.Slots) {
                bytes += s.File ? s.File.Blob.size : 0;
                const m = s.O.Required && !s.File ? _TF("Choose an image first", "Error when an AI needs an image and none is chosen") : (bytes > MaxFileBytes ? _T("Too large: at most {0} together", Sw.Format.Bytes(MaxFileBytes, 0), "Error when the chosen files are too large.{0} is the largest size, ex: 45 MB") : null);
                s.SetError(m);
                if (m && !bad)
                    bad = s.E;
            }
            for (const x of t.Inputs)
                if (x.Validate() && !bad) {
                    bad = x.E;
                    if (x.Advanced)
                        t.ShowAdvanced(true);
                }
            if (bad) {
                bad.scrollIntoView({ block: "center" });
                const c = bad.querySelector("textarea, input:not([type=file]), button");
                if (c)
                    c.focus({ preventScroll: true });
            }
            return !bad;
        }

        /**
         * Use a pasted image: the first empty slot, else the first one.
         * @param {File} file - The file.
         * @returns {boolean} True when it was used.
         */
        Paste(file) {
            const s = this.Slots.find(x => !x.O.Audio && !x.File) || this.Slots.find(x => !x.O.Audio);
            return !!s && s.Take(file);
        }

        /** Free the previews. */
        Dispose() {
            this.Slots.forEach(s => s.Dispose());
        }
    }

    /** @type {boolean} The Advanced part is open */
    ComfyCreateForm.AdvancedOpen = false;

    /** The largest seed (a random one is 1 to this) */
    ComfyCreateForm.MaxSeed = MaxSeed;

    window.ComfyCreateForm = ComfyCreateForm;
    window.comfyCreateTypes = comfyCreateTypes;
    window.comfyCreateClock = comfyCreateClock;
    window.comfyCreateResizer = comfyCreateResizer;
})();
