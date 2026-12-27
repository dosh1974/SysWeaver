/**
 * @file media_player_effect.js
 * WebGL GLSL effect player (MediaPlayerEffect) and the image texture provider (MediaPlayerImageTexture).
 *
 * Loading: included by MediaPlayer.Init (only when window.MediaLoadAll is set) or lazily by MediaPlayer.Create
 * (together with media_effect_program.js) through MediaPlayer.Include; also loaded with static <script defer>
 * tags by the mediaView/backgroundEffects|imageEffects/index.html and *EffectsLib.html pages, which construct
 * MediaPlayerEffect directly.
 *
 * Globals defined: MediaPlayerParamsEffect, MediaPlayerEffect, MediaPlayerImageTexture (the audio texture, MediaPlayerAudioTexture,
 * is in media_player_audio.js).
 * At class definition time MediaPlayerEffect.DpiScale is read from localStorage["SysWeaver.Media.EffectDpiScale"].
 *
 * Dependencies: EffectProgramData / EffectProgram (media_effect_program.js); MediaPlayerTools
 * (media_player_tools.js: InitBase, IsDarkMode, Add/RemoveDarkModeChangeEvent, IsAttached, delay, waitEvent2,
 * OnCacheComplete); MediaPlayerTools.HashString and BlobToDataUrl (GetImage only); optional common/anim.js
 * (SmoothBool, SmoothValue, SpringAnimation, BounceAnimation, Smoothness) for dark-mode smoothing and the
 * CustomX/Y/Z animators.
 *
 * Conventions:
 * - The effect renders a fullscreen triangle; the fragment shader receives the uniforms time/iTime, iTimeDelta,
 *   resolution/iResolution, iFrame, iDate, mouse/iMouse, scroll, customDark (xyz = CustomX/Y/Z, w = dark mode
 *   0..1) and, with a texture provider, tex (or ShaderToy's iChannel0)/texUv/texSize, iChannelResolution[0], iChannelTime[0], iSampleRate.
 * - Texture providers (MediaPlayerImageTexture, MediaPlayerTextTexture, MediaPlayerAudioTexture) are duck-typed:
 *   Cache(haveLod), Apply(uvLoc, sizeLoc), ApplyClip(p), Dispose(), Width/Height; optional Update() (every frame), SampleRate.
 * - With a sound (FollowMedia, an audio texture) the effect plays on the sound's time line with its controls.
 * - Remote control: MediaPlayerTools.SetupMediaMessages maps MediaCustomX/Y/Z and MediaDebugLoseContext messages
 *   to SetCustomX/Y/Z and DebugLoseContext.
 */

/**
 * Parameters for an effect player; mirrors the C# type SysWeaver.MicroService.Media.MediaEffect
 * (field names match; values arrive as JSON). Instances are created by the MediaPlayerEffect constructor and
 * the supplied params are Object.assign'ed over these defaults.
 */
class MediaPlayerParamsEffect {
    /** @type {number} CSS width in px of the canvas (1280 if falsy); also the max extent for LimitSize and the backing-store width when not AdaptiveSize. Default 1920. */
    Width = 1920;
    /** @type {number} CSS height in px (Width * 9/16 if falsy). Default 1080. */
    Height = 1080;
    /** @type {number} Time multiplier for the time/iTime uniform; a value <= 0 also freezes iDate at MediaPlayerEffect.ZeroDate. Default 1. */
    Speed = 1;
    /** @type {boolean} Clamp the backing-store size to the Width/Height extent (long side <= max, short side <= min). Default false. */
    LimitSize = false;
    /** @type {boolean} Automatically adjust the global MediaPlayerEffect.DpiScale from measured draw time (ignored for Static). Default false (C# default is true). */
    DpiAdjust = false;
    /** @type {number} Fixed backing-store scale factor applied on top of the device pixel ratio. Default 1. */
    DpiScale = 1;
    /** @type {number} Pixel scale of a built (Effect Weaver) effect: the effect is drawn as on a canvas with 1 / PixelScale of the pixels, so its sizes in pixels are PixelScale times larger on the canvas while it stays as sharp as the backing store (ex: a frame effect on a 4K screen with the sizes it has on a 1080p one). Ignored by an effect that is not built by the server. Default 1. */
    PixelScale = 1;
    /** @type {boolean} Render a single frame (re-rendered on resize / dark-mode change) instead of animating. Default false. */
    Static = false;
    /** @type {boolean} Create the context with alpha and clear to transparent instead of opaque green (0,0.5,0,1). Default false. */
    Transparent = false;
    /** @type {boolean} The picture of the effect (its texture: an image, a video, a text) has transparency: the effect's SwTransparentImage constant (a setting, never guessed from the picture; false without a picture). Also set by an image / video marked Transparent and by the media line's word "transparent". Default false. */
    TransparentImage = false;
    /** @type {boolean} Backing store follows the element's client size x devicePixelRatio; set to false by Create when the texture dictates the size. Default true. */
    AdaptiveSize = true;
    /** @type {boolean} Use REPEAT wrapping on the S (U) axis of the texture (applied in render when ApplyTextue). Default false. */
    WrapU = false;
    /** @type {boolean} Use REPEAT wrapping on the T (V) axis of the texture (applied in render when ApplyTextue); render honors both WrapY and the C# name WrapV. Default false. */
    WrapY = false;
    /** @type {string|null} The url of a texture of an effect (MediaPlayer.Create): an image, or a sound (by its extension, see MediaPlayer.IsAudioUrl) that plays with the effect and is its audio texture. Default null. */
    Texture = null;
    /** @type {boolean} Obsolete, not read: WebGL 2 is always used when available (kept so stored params still load). */
    WebGL2 = false;
    /** @type {boolean} Generate mipmaps for the texture (read by the texture providers via EffectParams.MipMap). Default false. */
    MipMap = false;
    /** @type {boolean} Context antialias flag (retried without antialias when context creation fails). Default false. */
    AntiAlias = false;
    /** @type {string|null} Element id whose scroll position feeds the scroll uniform (resolved by GetElementFromId; null = top document body). Default null. */
    ScrollId = null;
    /** @type {string|null} Element id whose mousemove events feed the mouse/iMouse uniforms. Default null. */
    MouseId = null;
    /** @type {boolean} Enable mouse tracking on the top document body when MouseId is not given. Default false. */
    MouseEnable = false;
    /** @type {boolean} Declared; not read in this folder. Default false. */
    ImageSize = false;
    /** @type {boolean} Log the effect's default parameter values (pretty JSON) on Create. Default false. */
    ShowVars = false;
    /** @type {object|string|null} Effect parameter values (object or JSON string) validated into EffectProps by Create. Default null (= effect defaults). */
    FxProps = null;
    /** @type {string|null} "dark" or "light" to fix dark mode instead of tracking the top page's theme. Default null. */
	ForceMode = null;
    /** @type {number} Dark-mode transition time in ms (SmoothBool from anim.js); 0 disables smoothing. Default 200. */
    DarkModeSwitch = 200;
    /** @type {number} Initial value of the customDark.x uniform channel. Default 0. */
    CustomX = 0;
    /** @type {number} Initial value of the customDark.y uniform channel. Default 0. */
    CustomY = 0;
    /** @type {number} Initial value of the customDark.z uniform channel. Default 0. */
    CustomZ = 0;
    /** @type {string|function|null} Animator spec for CustomX (see MediaPlayerEffect.GetAnimFn); null = plain value. Default null. */
    CustomAnimX = null;
    /** @type {string|function|null} Animator spec for CustomY (see MediaPlayerEffect.GetAnimFn). Default null. */
    CustomAnimY = null;
    /** @type {string|function|null} Animator spec for CustomZ (see MediaPlayerEffect.GetAnimFn). Default null. */
    CustomAnimZ = null;
    /** @type {number} Seconds added to the time uniform (after Speed scaling). Default 0. */
    Offset = 0;
    /** @type {number[]|null} The live controls of an Effect Weaver effect (iMouse x, y, z, w in [0, 1]); null or a missing value = the effect's default. Default null. */
    Controls = null;
    /** @type {boolean} An Effect Weaver effect with a still next to it (same name, .jpg or .png) shows the still while it compiles and cross-fades to the effect on its first frame (the player counts as loaded at once). Default true. */
    Poster = true;
}

/**
 * Plays a GLSL effect in a <canvas> using WebGL, optionally sampling a texture produced by a texture provider
 * (image or text). Created by MediaPlayer.Create (Effect, or Image/Text with Effect), by GetImage, or directly by
 * the effect pages. Follows the common player interface set up by MediaPlayerTools.InitBase.
 * Lifecycle: constructor -> Cache (fetch .glsl + Create) -> Play (requestAnimationFrame render loop) /
 * Pause / Stop / Seek -> OnDispose. Lost contexts are recovered by Validate.
 * The canvas carries the expando property canvas.This = player.
 */
class MediaPlayerEffect {

    /**
     * Global adaptive DPI scale (0.125..1) shared by all effects, read from
     * localStorage["SysWeaver.Media.EffectDpiScale"] at load (default 1) and updated/persisted by AdjustDpi.
     * @type {number}
     */
    static DpiScale = parseFloat(localStorage.getItem("SysWeaver.Media.EffectDpiScale") ?? "1");

    /**
     * Longest wait (ms) of GetImage for a GPU draw time sample; after it the image is taken anyway.
     * @type {number}
     */
    static GetImageTimeoutMs = 1500;

    /**
     * Wait (ms) of GetImage for the first GPU timer result: without any result by then, the GPU does not deliver them
     * (headless or software rendering) and the image is taken at once (draw time unknown).
     * @type {number}
     */
    static GetImageFirstSampleMs = 400;

    /**
     * The url of the server api that builds Effect Weaver effects (MediaService.BuildEffect, "mediaView/Api/BuildEffect" next to this
     * script's folder), null when the script url is unknown.
     * @type {string|null}
     */
    static BuildApiUrl = (() => {
        try {
            const s = document.currentScript?.src;
            return s ? new URL("../mediaView/Api/BuildEffect", s).href : null;
        }
        catch {
            return null;
        }
    })();

    /** @type {Set<string>} Effects (url) without a still next to them. */
    static NoPoster = new Set();

    /** @type {number} The cross-fade (ms) from the still (poster) to the effect's first frame. */
    static PosterFadeMs = 500;

    /**
     * Loads the still of an effect: the file next to it with the same name, .jpg, else .png.
     * @param {string} url - URL of the .glsl effect.
     * @returns {Promise<HTMLImageElement|null>} The decoded image, null when there is none.
     */
    static async LoadPoster(url) {
        let u;
        try {
            u = new URL(url, location.href);
        }
        catch {
            return null;
        }
        if (!/\.glsl$/i.test(u.pathname))
            return null;
        //  (an effect without a still: asked once per page, not by every player of it (a 404 each time))
        const key = u.href;
        if (MediaPlayerEffect.NoPoster.has(key))
            return null;
        for (const ext of [".jpg", ".png"]) {
            const img = new Image();
            //  (a still of another site is only usable as a texture with cors)
            if (u.origin !== location.origin)
                img.crossOrigin = "anonymous";
            u.pathname = u.pathname.replace(/\.(glsl|jpg)$/i, ext);
            img.src = u.href;
            try {
                await img.decode();
                return img;
            }
            catch {
            }
        }
        MediaPlayerEffect.NoPoster.add(key);
        return null;
    }

    /** @type {Map<string, Promise<object|null>>} Recent builds (key: target + source), so galleries and context restores don't ask again. */
    static Builds = new Map();

    /**
     * Builds an Effect Weaver effect on the server the way Effect Weaver builds it (the same code as Effect Saver, VjWeaver and the
     * editor): the Ew snippets the effect calls inserted, the ShaderToy uniforms and main(), the vertex stage.
     * @param {string} src - The effect source.
     * @param {string} name - The effect name or url (messages).
     * @param {boolean} gl2 - Build for WebGL2 (GLSL ES 3.00), else WebGL1 (GLSL ES 1.00).
     * @param {boolean} alpha - Keep the alpha output of the effect (transparent canvas).
     * @returns {Promise<{Program:string, Es3:boolean, Vertex:boolean, Controls:number[], ControlNames:string[]}|null>} The build, null when
     * the server can't build it (no api: a page without the media service, or an error; logged).
     */
    static BuildEffect(src, name, gl2, alpha) {
        const url = MediaPlayerEffect.BuildApiUrl;
        if (!url)
            return Promise.resolve(null);
        const key = (gl2 ? "2" : "1") + (alpha ? "a" : "o") + src;
        const builds = MediaPlayerEffect.Builds;
        let b = builds.get(key);
        if (b)
            return b;
        b = (async () => {
            try {
                const res = await fetch(new Request(url, {
                    method: "POST",
                    mode: "cors",
                    cache: "default",
                    headers: { "Content-Type": "application/json" },
                    body: JSON.stringify({ Source: src, Name: name, Gl2: gl2, Alpha: alpha }),
                }));
                if (res.status !== 200) {
                    console.warn("Failed to build effect \"" + name + "\", status: " + res.status);
                    return null;
                }
                const r = await res.json();
                if (!r?.Program)
                    console.warn("Failed to build effect \"" + name + "\"");
                return r?.Program ? r : null;
            }
            /* SwWeb:allow ux-fbk-5 (a server build that fails is not a user action: the effect then compiles from its own source, and a source that fails shows its compile error) */
            catch (e) {
                console.warn("Failed to build effect \"" + name + "\", " + e.message);
                return null;
            }
        })();
        if (builds.size >= 32)
            builds.delete(builds.keys().next().value);
        builds.set(key, b);
        //  A failed build is asked again next time
        b.then(r => {
            if ((!r) && (builds.get(key) === b))
                builds.delete(key);
        });
        return b;
    }


    /** The most images kept (MediaPlayerEffect.SaveImage), the oldest go first. */
    static MaxImages = 400;

    /**
     * The key of a kept image of an effect.
     * @param {string} cacheName - Cache namespace (e.g. gallery name).
     * @param {string} url - URL of the .glsl effect.
     * @returns {Promise<string>} The key.
     */
    static async ImageKey(cacheName, url) {
        return cacheName + "." + await MediaPlayerTools.HashString(url);
    }

    /**
     * The database of the kept images ("SysWeaver.EffectImages", store "images"). Never the local storage: an image is up to 400 KB and
     * the whole site has about 5 MB there. Images that are in the local storage are removed when it is opened.
     * @returns {Promise<?IDBDatabase>} The database, null when the browser has none.
     */
    static ImageDb() {
        return MediaPlayerEffect.ImageDbOpened ??= new Promise(resolve => {
            try {
                for (const key of Object.keys(localStorage))
                    if (key.startsWith("SysWeaver.EffectInfo."))
                        localStorage.removeItem(key);
            }
            catch {
                //  (no local storage)
            }
            try {
                const r = indexedDB.open("SysWeaver.EffectImages", 1);
                r.onupgradeneeded = () => r.result.createObjectStore("images").createIndex("At", "At");
                r.onsuccess = () => resolve(r.result);
                r.onerror = r.onblocked = () => resolve(null);
            }
            catch {
                resolve(null);
            }
        });
    }

    /**
     * Read a kept image.
     * @param {string} key - The key (ImageKey).
     * @returns {Promise<?{R: Array, T: string, At: number}>} The result of GetImage, the etag of the effect and when it was made; null if there is none.
     */
    static async LoadImage(key) {
        const db = await MediaPlayerEffect.ImageDb();
        return db && await new Promise(resolve => {
            try {
                const r = db.transaction("images").objectStore("images").get(key);
                r.onsuccess = () => resolve(r.result ?? null);
                r.onerror = () => resolve(null);
            }
            catch {
                resolve(null);
            }
        });
    }

    /**
     * Keep an image; above MaxImages the oldest are removed. An image that can't be kept is made again next time.
     * @param {string} key - The key (ImageKey).
     * @param {Array} result - The result of GetImage.
     * @param {string} etag - The etag of the effect.
     * @returns {Promise<void>}
     */
    static async SaveImage(key, result, etag) {
        const db = await MediaPlayerEffect.ImageDb();
        if (!db)
            return;
        try {
            const images = db.transaction("images", "readwrite").objectStore("images");
            images.put({ R: result, T: etag, At: Date.now() }, key);
            images.count().onsuccess = counted => {
                let over = counted.target.result - MediaPlayerEffect.MaxImages;
                if (over > 0)
                    images.index("At").openCursor().onsuccess = e => {
                        const oldest = e.target.result;
                        if (!oldest || over-- <= 0)
                            return;
                        oldest.delete();
                        oldest.continue();
                    };
            };
        }
        catch (ex) {
            console.warn("Failed to keep an effect image: " + ex.message);
        }
    }

    /** Create a screenshot of an effect.
     * Keeps the screen shot in the browser's database (ImageDb; made again if the etag changes)
     * Used by the *EffectsLib.html thumbnail galleries. Key: ImageKey(cacheName, url), value {R: result, T: etag, At: time}.
     * If cached, re-fetches url and returns the cached result when the etag is unchanged. Otherwise creates an
     * off-screen effect (position absolute, top -10000px, appended to document.body), caches it, seeks to 5 s,
     * plays until a GPU timer sample exists (when a timer query is available), stops, encodes the canvas as
     * JPEG, disposes the player and converts the blob to a data URI.
     * @param {string} cacheName - Cache namespace (e.g. gallery name).
     * @param {string} url - URL of the .glsl effect.
     * @param {MediaPlayerParamsEffect|object} mp - Effect params.
     * @param {function(WebGLRenderingContext):object} [ct] - Optional texture provider factory.
     * @returns {Promise<Array>} [dataUri, compilationTimeMs, avgDrawTimeMs], or [null, errorMessage] on failure.
     */
    static async GetImage(cacheName, url, mp, ct) {
        const key = await MediaPlayerEffect.ImageKey(cacheName, url);
        try {
            try {
                const data = await MediaPlayerEffect.LoadImage(key);
                if (data) {
                    const r = new Request(url, {
                        method: "GET",
                        mode: "cors",
                        cache: "default",
                    });
                    const res = await fetch(r);
                    if (res.status == 200) {
                        const et = res.headers.get("etag");
                        if (data.T === et)
                            return data.R;
                    }
                }
            }
            catch (ce) {
                console.warn("Failed to load cached effect image: " + ce.message);
            }
            const effect = new MediaPlayerEffect(url, mp, ct);
            //  (the image of the effect itself, never its still)
            effect.NoPoster = true;
            const ee = effect.Element;
            ee.style.position = "absolute";
            ee.style.top = "-10000px";
            document.body.appendChild(ee);
            await effect.Cache(true);
            const compilationTime = effect.Program.CompilationTime;
            const etag = effect.Etag;
            effect.Seek(5);
            await effect.Play();
            //  Wait for a GPU draw time sample, at most GetImageTimeoutMs: some GPUs / drivers never deliver timer query results
            //  (the wait had no limit, so one effect kept every later gallery card on "Rendering..."). Without a full sample the
            //  best partial measurement is used (0 = unknown); the image itself is the same.
            //  When not a single timer result arrived within GetImageFirstSampleMs the GPU does not deliver them (headless /
            //  software rendering): stop waiting then, so a gallery card takes about 0.4 s instead of 1.5 s more.
            if (effect.Query) {
                const start = performance.now();
                const until = start + MediaPlayerEffect.GetImageTimeoutMs;
                const first = start + MediaPlayerEffect.GetImageFirstSampleMs;
                while (effect.AvgDrawTimeMs <= 0 && performance.now() < until) {
                    if (effect.MeasureCount <= 0 && performance.now() > first)
                        break;
                    await MediaPlayerTools.delay(1);
                }
            }
            let avgDrawTimeMs = effect.AvgDrawTimeMs;
            if (avgDrawTimeMs <= 0 && effect.MeasureCount > 0 && effect.TotalTime < 100000000000.0)
                avgDrawTimeMs = effect.TotalTime;
            await effect.Stop();
            const image = await new Promise((resolve, reject) => {
                effect.Element.toBlob(data => {
                    if (data) {
                        resolve(data);
                    } else
                        reject();
                }, "image/jpeg", 0.92);   // the quality of the original thumbnails (it passed 70, out of range: the browser default 0.92)
            });
            await effect.OnDispose();
            url = await MediaPlayerTools.BlobToDataUrl(image);
            const ret = [url, compilationTime, avgDrawTimeMs];
            await MediaPlayerEffect.SaveImage(key, ret, etag);
            return ret;
        }
        catch (ex) {
            console.warn("Failed to read effect \"" + url + "\", " + ex.message);
            return [null, ex.message];
        }
    }


    /**
     * Finds an element by id in this window or up to 9 parent windows (stops at top).
     * @param {string} [id] - Element id.
     * @returns {HTMLElement} The element, or top.document.body when id is empty, not found or access throws (cross-origin).
     */
    static GetElementFromId(id) {
        const tw = MediaPlayerTools.ThemeWindow(); // top, or this window when top is cross-origin (used to throw)
        if (!id)
            return tw.document.body;
        try {
            let win = window;
            for (let j = 0; j < 10; ++j) {
                const i = win.document.getElementById(id);
                if (i)
                    return i;
                if (win == tw)
                    break;
                const pw = win.parent;
                if (pw === win)
                    break;
                win = pw;
                if (!win)
                    break;
            }
        }
        catch {
        }
        return tw.document.body;
    }

    /**
     * Creates the WebGL context on the canvas ("webgl2" when available, else "webgl"; antialias = AntiAlias,
     * alpha = Transparent, no depth/stencil, no preserveDrawingBuffer; retries without antialias), enables
     * OES_standard_derivatives and EXT_shader_texture_lod, creates the fullscreen-triangle vertex buffer Pos
     * ([-1,1, 3,1, -1,-3]), creates Texture via CreateTextureFn(gl) and a timer Query
     * ({E: ext, Q: query, IsQ: false}) when EXT_disjoint_timer_query exists.
     * Params.WebGL2 is no longer read (WebGL 2 is always used when the browser has it).
     * @param {boolean} [preferGl2] - Use "webgl2" when available, else "webgl" (false only for a raw GLSL ES 1.00 shader that needs WebGL 1 extensions).
     * @throws {Error} "Can't initiate WebGL!" when no context can be created.
     * @returns {void}
     */
    InitGL(preferGl2) {
        const t = this;
        const params = t.Params;
        const e = t.Element;
        const glp = {
            antialias: params.AntiAlias,
            depth: false,
            stencil: false,
            alpha: params.Transparent,
            preserveDrawingBuffer: false,
        };
        let glver = preferGl2 ? "webgl2" : "webgl";
        let gl = e.getContext(glver, glp);
        if (!gl) {
            if (glp.antialias) {
                glp.antialias = false;
                gl = e.getContext(glver, glp);
            }
        }
        if ((!gl) && preferGl2)
            gl = e.getContext("webgl", glp);
        if (!gl)
            throw new Error(typeof _TF === "function" ? _TF("Can't initiate WebGL!", "Reason on the error state of the media viewer: the browser can't draw the effect, WebGL is not available") : "Can't initiate WebGL!"); // (the player also runs on lean pages without the core)
        t.GL = gl;
        gl.getExtension("OES_standard_derivatives");
        gl.getExtension("EXT_shader_texture_lod");
        const pos = gl.createBuffer();
        t.Pos = pos;
        gl.bindBuffer(gl.ARRAY_BUFFER, pos);
        const positions = [
            -1, 1,
            3, 1,
            -1, -3,
        ];
        gl.bufferData(gl.ARRAY_BUFFER, new Float32Array(positions), gl.STATIC_DRAW);
        const createTextureFn = t.CreateTextureFn;
        if (createTextureFn)
            t.Texture = createTextureFn(gl);
        //  The GPU timer: WebGL 2 has its own extension (EXT_disjoint_timer_query is WebGL 1 only: a WebGL 2 context, ex: every Effect Weaver
        //  build, had no GPU time but the frame time), with the context's query objects
        const gl2 = (typeof WebGL2RenderingContext !== "undefined") && (gl instanceof WebGL2RenderingContext);
        const ext = gl2 ? gl.getExtension("EXT_disjoint_timer_query_webgl2") : gl.getExtension("EXT_disjoint_timer_query");
        if (ext) {
            t.Query =
            {
                E: ext,
                Q: gl2 ? gl.createQuery() : ext.createQueryEXT(),
                IsQ: false,
                Gl2: gl2,
            };
        }
    }

    /**
     * Creates the player and its <canvas> (not yet loaded; call Cache).
     * Merges params over MediaPlayerParamsEffect defaults, sets the canvas CSS size to Width x Height, calls
     * MediaPlayerTools.InitBase, sets CompilationTime = -1, resets counters and applies the clip.
     * Dark mode: fixed by params.ForceMode, otherwise read from the top page and tracked through
     * MediaPlayerTools.AddDarkModeChangeEvent (optionally smoothed with SmoothBool when anim.js is loaded,
     * not Static and DarkModeSwitch > 0). Creates the CustomX/Y/Z animators with GetAnimFn.
     * @param {string} url - URL of the .glsl effect source.
     * @param {MediaPlayerParamsEffect|object} [params] - Effect params.
     * @param {function(WebGLRenderingContext):object} [createTextureFn] - Factory for a texture provider
     * (MediaPlayerImageTexture / MediaPlayerTextTexture / MediaPlayerAudioTexture), called from InitGL.
     * @param {MediaPlayerAudio} [media] - A sound that plays with the effect (an audio texture): see FollowMedia.
     */
    constructor(url, params, createTextureFn, media) {
        const t = this;
        const cp = new MediaPlayerParamsEffect();
        if (params)
            Object.assign(cp, params);
        params = cp;
        const e = document.createElement("canvas");
        e.This = t;
        t.Params = params;
        t.CreateTextureFn = createTextureFn;
        t.ResumeTime = 0;
        t.CurrentTime = 0;
        t.Rendered = false;
        t.Program = null;
        const w = params.Width ? params.Width : 1280;
        const h = params.Height ? params.Height : (w * 9 / 16);
        e.style.width = w + "px";
        e.style.height = h + "px";
        t.HaveVisual = true;
        t.CanPlay = true;
        t.Url = url;
        t.Source = url;
        t.CurrentPosition = 0;
        t.FrameIndex = 0;
        MediaPlayerTools.InitBase(t, e, params);
        t.Width = w;
        t.Height = h;
        t.CompilationTime = -1;
        t.ResetCounters();
        t.ApplyClip();
		if (params.ForceMode)
		{
			t.IsDarkMode = params.ForceMode === "dark";
		}else {
			t.IsDarkMode = MediaPlayerTools.IsDarkMode();
			const smooth = ((!params.Static) && (typeof Smoothness === "object") && (params.DarkModeSwitch > 0)) ? new SmoothBool(null, t.IsDarkMode, params.DarkModeSwitch, Smoothness.Smooth) : null;
			t.SmoothDark = smooth;
			/**
			 * Dark-mode change callback (registered with MediaPlayerTools.AddDarkModeChangeEvent): updates IsDarkMode,
			 * re-renders immediately when Static, and feeds the SmoothDark smoother.
			 * @param {boolean} isDark - New dark-mode state.
			 * @returns {void}
			 */
			t.DarkModeChanged = isDark =>
			{
				t.IsDarkMode = isDark;
				if (params.Static)
				{
					t.Rendered = false;
					MediaPlayerEffect.render(t);
				}
				if (smooth)
					smooth.Update(null, isDark);
			};
			MediaPlayerTools.AddDarkModeChangeEvent(t.DarkModeChanged);
		}
		t.CustomX = MediaPlayerEffect.GetAnimFn(params.CustomAnimX, params.CustomX);
		t.CustomY = MediaPlayerEffect.GetAnimFn(params.CustomAnimY, params.CustomY);
		t.CustomZ = MediaPlayerEffect.GetAnimFn(params.CustomAnimZ, params.CustomZ);
        if (media)
            t.FollowMedia(media);
    }

    /** @type {MediaPlayerAudio|MediaPlayerVideo|null} The sound / video that plays with the effect (FollowMedia), null when none. */
    Media = null;

    /**
     * @type {number} With a media (FollowMedia): seconds added to the media time for the effect's clock (iTime), the time of the loops
     * before, so the effect runs on when its media loops (render; reset by Stop). The time line (GetPos, Duration) stays the media's.
     */
    LoopOffset = 0;

    /** @type {boolean} The media was moved on purpose (Seek / Stop): its next position change is no loop (render). */
    MediaSeeked = false;

    /** @type {number|undefined} The effect's clock of the last frame (iTime before Speed / Offset; the media time + LoopOffset). */
    EffectClock = undefined;

    /**
     * Plays a sound or a video with the effect, on one time line: the effect time is the media's position, and the player's controls are the
     * media's (play, pause, stop, seek, speed, loop / once, mute, volume), so the effect has the controls of an audio / video player. Its end
     * ends the effect. A media of another site is loaded with cors (else its analysis is silence / WebGL refuses its frames).
     * A video (MediaPlayerVideoTexture): its sound when it has one (Stream), it plays inline, and a paused effect draws again when the video
     * has the frame of a seek (the frame arrives after the seek call).
     * @param {MediaPlayerAudio|MediaPlayerVideo} media - The (not yet loaded) player.
     * @returns {void}
     */
    FollowMedia(media) {
        const t = this;
        t.Media = media;
        t.HaveAudio = media.HaveAudio !== false;
        try {
            if (new URL(media.Url, location.href).origin !== location.origin)
                media.Element.crossOrigin = "anonymous";
        }
        catch {
        }
        if (media.Element instanceof HTMLVideoElement) {
            const ve = media.Element;
            //  (iOS: not full screen on play; the element isn't shown, the effect draws its frames)
            ve.playsInline = true;
            ve.setAttribute("playsinline", "");
            const redraw = () => {
                if ((!t.Paused) || (!t.GL))
                    return;
                if (t.Texture)
                    t.Texture.Dirty = true;
                t.Rendered = false;
                MediaPlayerEffect.render(t);
            };
            ve.addEventListener("seeked", redraw);
            ve.addEventListener("loadeddata", redraw);
        }
        //  The state is the sound's
        for (const k of ["Volume", "Muted", "Looping", "Duration", "AtEnd", "Rate", "MaxRate"])
            Object.defineProperty(t, k, { get: () => media[k], set: v => media[k] = v, configurable: true, enumerable: true });
        const proto = MediaPlayerEffect.prototype;
        t.Mute = () => media.Mute();
        t.UnMute = () => media.UnMute();
        t.SetVolume = v => media.SetVolume(v);
        t.ResetVolume = () => media.ResetVolume();
        t.GetTrueVolume = () => media.GetTrueVolume();
        t.Loop = () => media.Loop();
        t.Once = () => media.Once();
        t.SetRate = r => media.SetRate(r);
        t.GetPos = () => media.GetPos();
        t.Play = async () => {
            if (!t.Paused)
                return;
            await media.Play();
            if (!media.Paused)
                await proto.Play.call(t);
        };
        t.Pause = async () => {
            await media.Pause();
            await proto.Pause.call(t);
            t.RenderTail();
        };
        //  (a seek / stop moves the media on purpose: not a loop, the effect's clock follows it; a stop starts the clock again)
        t.Stop = async () => {
            t.MediaSeeked = true;
            t.LoopOffset = 0;
            await media.Stop();
            await proto.Stop.call(t);
            t.RenderTail();
        };
        t.Seek = async time => {
            t.MediaSeeked = true;
            await media.Seek(time);
            t.Rendered = false;
            if (t.Paused) {
                await t.Validate();
                MediaPlayerEffect.render(t);
            }
        };
        t.OnDispose = async () => {
            await proto.OnDispose.call(t);
            await media.OnDispose();
            media.Analyser?.Dispose();
        };
        media.OnLoop = () => t.OnLoop();
        media.OnEnded = async () => {
            await proto.Pause.call(t);
            t.RenderTail();
            await t.OnEnded();
        };
    }

    /** @type {number} Longest time (ms) RenderTail renders after the sound stopped. */
    static TailMs = 3000;

    /**
     * The sound stopped (its end, pause, stop): the analysis goes on (the analyser gets silence) and the effect keeps rendering, at the
     * stopped time, until its texture is silent (the fft window has passed and the smoothing faded out; at most TailMs), so the
     * spectrum / waveform fall to zero instead of freezing with the last values.
     * @returns {void}
     */
    RenderTail() {
        const t = this;
        const tex = t.Texture;
        if ((!tex) || (typeof tex.Quiet !== "boolean"))
            return;
        t.TailUntil = performance.now() + MediaPlayerEffect.TailMs;
        if (t.Tailing)
            return;
        t.Tailing = true;
        const step = () => {
            //  (playing again: the frame loop draws; disposed / lost context: nothing to draw)
            if ((!t.Paused) || t.IsAnimating || (!t.GL) || (!t.Texture) || (performance.now() > t.TailUntil)) {
                t.Tailing = false;
                return;
            }
            t.Rendered = false;
            MediaPlayerEffect.render(t);
            //  (one more frame after the data turned silent: that frame drew it)
            if (t.Texture.Quiet && t.TailQuiet) {
                t.Tailing = false;
                t.TailQuiet = false;
                return;
            }
            t.TailQuiet = t.Texture.Quiet;
            requestAnimationFrame(step);
        };
        t.TailQuiet = false;
        requestAnimationFrame(step);
    }

	/**
	 * Sets the customDark.x channel (target of the MediaCustomX message). If m.Anim is given the channel
	 * animator is replaced by GetAnimFn(m.Anim, m.Start ?? m.Value) (Start only when numeric) before Set(m.Value).
	 * @param {{Value:number, Anim?:string, Start?:number}} m - Message payload.
	 * @returns {void}
	 */
	SetCustomX(m)
	{
		this.SetCustom("CustomX", m);
	}

	/**
	 * Sets the customDark.y channel (target of the MediaCustomY message); see SetCustomX.
	 * @param {{Value:number, Anim?:string, Start?:number}} m - Message payload.
	 * @returns {void}
	 */
	SetCustomY(m)
	{
		this.SetCustom("CustomY", m);
	}

	/**
	 * Sets the customDark.z channel (target of the MediaCustomZ message); see SetCustomX.
	 * @param {{Value:number, Anim?:string, Start?:number}} m - Message payload.
	 * @returns {void}
	 */
	SetCustomZ(m)
	{
		this.SetCustom("CustomZ", m);
	}

	/**
	 * Shared implementation of SetCustomX/Y/Z: if m.Anim is given the channel animator is replaced by
	 * GetAnimFn(m.Anim, m.Start ?? m.Value) (Start only when numeric) before Set(m.Value).
	 * @param {string} name - "CustomX", "CustomY" or "CustomZ".
	 * @param {{Value:number, Anim?:string, Start?:number}} m - Message payload.
	 * @returns {void}
	 */
	SetCustom(name, m)
	{
		const v = m.Value;
		let n = this[name];
		if (m.Anim)
		{
			const sv = m.Start;
			n = MediaPlayerEffect.GetAnimFn(m.Anim, typeof sv === "number" ? sv : v);
			this[name] = n;
		}
		n.Set(v);
	}


	/**
	 * Builds a channel animator for a customDark component.
	 * Spec forms (CSV, classes from common/anim.js):
	 * - null/empty: plain value.
	 * - function: Get = f, Set is a no-op.
	 * - "SmoothBool[,delayMs=200[,smoothness=Smoothness.Normal]]": value != 0 as a smoothed boolean.
	 * - "SmoothValue[,delayMs=200]": smoothed value.
	 * - "Spring[,frequency=7,initialLength=100,decay=90,snap=0.01]" and
	 *   "Bounce[,initialVelocity=5,gravity=10,restitution=0.8,restVelocity=0.1,normalize=true,startAtPeak=false]":
	 *   Get = curve value at the time since the last Set x magnitude; Set = new magnitude and restart.
	 * - Unknown names: plain value.
	 * @param {string|function|null} f - Animator spec.
	 * @param {number} [v=0] - Initial value (magnitude for Spring/Bounce).
	 * @returns {{Get:function():number, Set:function(number):void}} The animator.
	 */
	static GetAnimFn(f, v)
	{
		if (!v)
			v = 0;
		if (!f)
		{
			let val = v;
			/** @returns {number} The current plain value. */
			const Get = () => val;
			/** @param {number} nv - New value. */
			const Set = nv => val = nv;
			return { Get, Set };
        }
        if (typeof f === "function") {

            /** @returns {number} The value computed by the supplied function. */
            const Get = f;
            /** No-op: a function animator can't be set. @param {number} nv - Ignored. */
            const Set = nv => { };
            return { Get, Set };
        }
		const c = f.split(',');
		const cl = c.length;
		if (c[0] === "SmoothBool")
		{
			const delay = cl > 1 ? parseFloat(c[1]) : 200;
			const sm = cl > 2 ? parseInt(c[2]) : Smoothness.Normal;
			const anim = new SmoothBool(null, v !== 0, delay, sm);
			/** @returns {number} The smoothed 0..1 value now. */
			const Get = () => anim.ValueAt();
			/** @param {number} nv - New target (non-zero = true). */
			const Set = nv => anim.Update(null, nv !== 0);
			return { Get, Set };
		}
		if (c[0] === "SmoothValue")
		{
			const delay = cl > 1 ? parseFloat(c[1]) : 200;
			const anim = new SmoothValue(null, v, delay);
			/** @returns {number} The smoothed value now. */
			const Get = () => anim.ValueAt();
			/** @param {number} nv - New target value. */
			const Set = nv => anim.Update(null, nv);
			return { Get, Set };
		}
        if (c[0] === "Spring") {
            const frequency = cl > 1 ? parseFloat(c[1]) : 7;
            const initialLength = cl > 2 ? parseFloat(c[2]) : 100;
            const decay = cl > 3 ? parseFloat(c[3]) : 90;
            const snap = cl > 4 ? parseFloat(c[4]) : 0.01;
            let mag = v;
            let startTime = performance.now();
            const anim = new SpringAnimation(frequency, initialLength, decay, snap);
            /** @returns {number} Spring curve at the time since the last Set, times the magnitude. */
            const Get = () => anim.ValueAt(performance.now() - startTime) * mag;
            /** @param {number} nv - New magnitude; restarts the spring. */
            const Set = nv => {
                mag = nv;
                startTime = performance.now();
            };
            return { Get, Set };
        }
        if (c[0] === "Bounce") {
            const initialVelocity = cl > 1 ? parseFloat(c[1]) : 5;
            const gravity = cl > 2 ? parseFloat(c[2]) : 10;
            const restitution = cl > 3 ? parseFloat(c[3]) : 0.8;
            const restVelocity = cl > 4 ? parseFloat(c[4]) : 0.1;
            const normalize = cl > 5 ? (c[5] === "true") : true;
            const startAtPeak = cl > 6 ? (c[6] === "true") : false;
            let mag = v;
            let startTime = performance.now();
            const anim = new BounceAnimation(initialVelocity, gravity, restitution, restVelocity, normalize, startAtPeak);
            /** @returns {number} Bounce curve at the time since the last Set, times the magnitude. */
            const Get = () => anim.ValueAt(performance.now() - startTime) * mag;
            /** @param {number} nv - New magnitude; restarts the bounce. */
            const Set = nv => {
                mag = nv;
                startTime = performance.now();
            };
            return { Get, Set };
        }
		{
			let val = v;
			/** @returns {number} The current plain value (unknown spec name). */
			const Get = () => val;
			/** @param {number} nv - New value. */
			const Set = nv => val = nv;
			return { Get, Set };
		}
	}


    /**
     * Applies a crop to the texture provider (overrides the InitBase default; effects use no CSS clip-path).
     * Without a texture nothing happens. Otherwise forwards to Texture.ApplyClip(p), sets ApplyTextue so the
     * next render re-binds the texture uniforms, and renders a frame if not animating (GetRender()()).
     * @param {object} [p] - Crop (MediaCrop-like) or undefined to use the provider's params.
     * @returns {void}
     */
    ApplyClip(p) {
        const t = this;
        if (t.Texture) {
            t.Texture.ApplyClip(p);
            t.ApplyTextue = true;
            t.GetRender()();
        }
    }

    /**
     * Binds the texture provider to texture unit 0 for a program: the sampler "tex" (else ShaderToy's "iChannel0"), texUv, texSize,
     * iChannelResolution[0] and iSampleRate (the sound's, else 44100).
     * @param {WebGLProgram} p - The program (in use).
     * @returns {boolean} True when the program samples the texture.
     */
    ApplyTexture(p) {
        const t = this;
        const tex = t.Texture;
        const gl = t.GL;
        if (!tex)
            return false;
        const tu = gl.getUniformLocation(p, "tex") ?? gl.getUniformLocation(p, "iChannel0");
        if (!tu)
            return false;
        gl.activeTexture(gl.TEXTURE0);
        tex.Apply(gl.getUniformLocation(p, "texUv"), gl.getUniformLocation(p, "texSize"));
        gl.uniform1i(tu, 0);
        const cr = gl.getUniformLocation(p, "iChannelResolution");
        if (cr)
            gl.uniform3f(cr, tex.Width || 0, tex.Height || 0, 1);
        const sr = gl.getUniformLocation(p, "iSampleRate");
        if (sr)
            gl.uniform1f(sr, tex.SampleRate || 44100);
        return true;
    }

	/** @type {{Get:function():number, Set:function(number):void}} customDark.x animator (initializer 0 is replaced in the constructor). */
	CustomX = 0;
	/** @type {{Get:function():number, Set:function(number):void}} customDark.y animator. */
	CustomY = 0;
	/** @type {{Get:function():number, Set:function(number):void}} customDark.z animator. */
	CustomZ = 0;

    /**
     * Releases all GL resources: unobserves the ResizeObserver, disposes the texture provider, the program and
     * the position buffer and clears GL (no-op for GL objects when there is no context).
     * @returns {void}
     */
    ReleaseGL() {
        const t = this;
        if (t.ResizeObserver)
            t.ResizeObserver.unobserve(t.Element);
        t.ResizeObserver = null;
        const gl = t.GL;
        if (!gl)
            return;
        t.ReleasePoster();
        t.GL = null;
        if (t.Texture)
            t.Texture.Dispose();
        t.Texture = null;
        if (t.Program)
            t.Program.Dispose();
        t.Program = null;
        if (t.Pos)
            gl.deleteBuffer(t.Pos);
        t.Pos = null;
        const q = t.Query;
        t.Query = null;
        if (q && !gl.isContextLost())
            try {
                if (q.Gl2)
                    gl.deleteQuery(q.Q);
                else
                    q.E.deleteQueryEXT(q.Q);
            }
            catch {
                //  (the context is going anyway)
            }
    }

    /**
     * Disposes the player: pauses, waits until the frame loop has stopped, unregisters DarkModeChanged,
     * removes the canvas from the DOM, releases GL and removes the mouse listener.
     * @returns {Promise<void>}
     */
    async OnDispose() {
        const t = this;
        await t.Pause();
        while (t.IsAnimating)
            await MediaPlayerTools.delay(1);
		MediaPlayerTools.RemoveDarkModeChangeEvent(t.DarkModeChanged);
        if (t.Element.parentNode)
            t.Element.remove();
        t.ReleaseGL();
        const rml = t.RemoveMouseListener;
        if (rml)
            rml();
        t.RemoveMouseListener = null;
    }

    /**
     * Resets the performance counters: TotalTime = 10000000 (min-tracking start), MeasureCount = 0,
     * AvgDrawTimeMs = 0, PrintCounter = 0.
     * @returns {void}
     */
    ResetCounters() {
        const t = this;
        t.TotalTime = 10000000;
        t.MeasureCount = 0;
        t.AvgDrawTimeMs = 0;
        t.PrintCounter = 0;
    }


    /**
     * The properties a compile depends on, as a text: Params.EffectProps without the live controls ("iMouseX" .. "iMouseW", see
     * EffectProgramData.ControlKeys), which the running effect reads from its uniforms.
     * @returns {string} The signature.
     */
    CompileSignature() {
        const ep = this.Params.EffectProps;
        //  (SwTransparentImage is compiled in)
        const tr = this.Params.TransparentImage ? "T" : "";
        if (!ep || (typeof ep !== "object"))
            return tr;
        const keys = EffectProgramData.ControlKeys;
        return tr + JSON.stringify(ep, (k, v) => keys.includes(k) ? undefined : v);
    }

    /** @type {number} How many times the shader was compiled (Compile calls), for tests and diagnostics. */
    CompileCount = 0;

    /**
     * Debounced recompile for live parameter edits (after Params.EffectProps changed). If a compile is running
     * only CompileAgain is flagged; otherwise after 50 ms runs Compile(() => CompileAgain) in a loop until no new
     * request arrived during the compile (the running compile is aborted when a new request arrives).
     * @returns {void}
     */
    LazyCompile() {
        const t = this;
        //  Only live controls changed (the properties "iMouseX" .. "iMouseW" are read while the effect runs): no compile, a new frame
        if ((!t.Compiling) && t.Program && (t.CompiledSignature === t.CompileSignature())) {
            t.GetRender()();
            return;
        }
        if (t.Compiling) {
            t.CompileAgain = true;
            return;
        }
        t.Compiling = true;
        setTimeout(async () => {
            for (; ;) {
                t.CompileAgain = false;
                await t.Compile(() => t.CompileAgain);
                if (!t.CompileAgain)
                    break;
            }
            t.Compiling = false;
        }, 50);
    }

    /**
     * Returns a function that renders a single frame when needed.
     * @returns {function():void} When not animating or Static: clears Rendered and renders one frame if the canvas
     * is attached; otherwise a no-op (the animation loop will render anyway).
     */
    GetRender() {
        const t = this;
        const params = t.Params;
        if ((!t.IsAnimating) || params.Static)
            return () => {
                t.Rendered = false;
                if (MediaPlayerTools.IsAttached(t.Element))
                    MediaPlayerEffect.render(t);
            }
        return () => { };
    }

    /**
     * Waits until the effect itself is shown: at once without a still, else when the effect compiled after the still (see Params.Poster).
     * A screenshot host waits for this, so it gets the effect and not the still.
     * @returns {Promise<boolean>} True when the effect compiled.
     */
    WhenReady() {
        return this.FirstFrame ?? Promise.resolve(this.CompilationTime >= 0);
    }

    /**
     * Creates the GL objects that draw the still (a tiny GLSL ES 1.00 program, compiled at once, and the image as a texture on unit 1).
     * @param {HTMLImageElement} img - The decoded still.
     * @returns {boolean} False when the still can't be drawn (then the effect loads as without a still).
     */
    InitPoster(img) {
        const t = this;
        const gl = t.GL;
        try {
            const vs = gl.createShader(gl.VERTEX_SHADER);
            gl.shaderSource(vs, "attribute vec2 position;uniform vec2 scale;varying vec2 uv;void main(){uv=(position*0.5)*scale+0.5;gl_Position=vec4(position,0,1);}");
            gl.compileShader(vs);
            const fs = gl.createShader(gl.FRAGMENT_SHADER);
            gl.shaderSource(fs, "precision mediump float;uniform sampler2D still;uniform float alpha;varying vec2 uv;void main(){gl_FragColor=vec4(texture2D(still,uv).rgb,alpha);}");
            gl.compileShader(fs);
            const p = gl.createProgram();
            gl.attachShader(p, vs);
            gl.attachShader(p, fs);
            gl.bindAttribLocation(p, 0, "position");
            gl.linkProgram(p);
            gl.deleteShader(vs);
            gl.deleteShader(fs);
            if (!gl.getProgramParameter(p, gl.LINK_STATUS)) {
                gl.deleteProgram(p);
                return false;
            }
            const tex = gl.createTexture();
            gl.activeTexture(gl.TEXTURE1);
            gl.bindTexture(gl.TEXTURE_2D, tex);
            gl.pixelStorei(gl.UNPACK_FLIP_Y_WEBGL, true);
            gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGB, gl.RGB, gl.UNSIGNED_BYTE, img);
            gl.pixelStorei(gl.UNPACK_FLIP_Y_WEBGL, false);
            gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.LINEAR);
            gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MAG_FILTER, gl.LINEAR);
            gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE);
            gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE);
            gl.activeTexture(gl.TEXTURE0);
            t.PosterImage = img;
            t.PosterGL = {
                P: p,
                T: tex,
                A: gl.getUniformLocation(p, "alpha"),
                S: gl.getUniformLocation(p, "scale"),
                I: gl.getUniformLocation(p, "still"),
                R: img.naturalWidth / Math.max(1, img.naturalHeight),
            };
            return true;
        }
        catch (e) {
            console.warn("Failed to show the still of \"" + t.Url + "\", " + e.message);
            return false;
        }
    }

    /**
     * Draws the still over the canvas (cover: cropped to the canvas aspect), blended with alpha.
     * @param {number} alpha - Opacity 0..1 (1 = the still only).
     * @param {number} w - Backing-store width.
     * @param {number} h - Backing-store height.
     * @returns {void}
     */
    DrawPoster(alpha, w, h) {
        const t = this;
        const ps = t.PosterGL;
        const gl = t.GL;
        gl.useProgram(ps.P);
        const ca = w / Math.max(1, h);
        const ia = ps.R;
        if (ca > ia)
            gl.uniform2f(ps.S, 1, ia / ca);
        else
            gl.uniform2f(ps.S, ca / ia, 1);
        gl.uniform1f(ps.A, alpha);
        gl.activeTexture(gl.TEXTURE1);
        gl.bindTexture(gl.TEXTURE_2D, ps.T);
        gl.uniform1i(ps.I, 1);
        gl.activeTexture(gl.TEXTURE0);
        gl.bindBuffer(gl.ARRAY_BUFFER, t.Pos);
        gl.enableVertexAttribArray(0);
        gl.vertexAttribPointer(0, 2, gl.FLOAT, false, 0, 0);
        if (alpha < 1) {
            gl.enable(gl.BLEND);
            gl.blendFunc(gl.SRC_ALPHA, gl.ONE_MINUS_SRC_ALPHA);
        }
        gl.drawArrays(gl.TRIANGLES, 0, 3);
        gl.disable(gl.BLEND);
        if (t.Program)
            gl.useProgram(t.Program.Program);
    }

    /**
     * Deletes the GL objects of the still (after the cross-fade, or with the context).
     * @returns {void}
     */
    ReleasePoster() {
        const t = this;
        const ps = t.PosterGL;
        t.PosterGL = null;
        t.PosterFade = 0;
        const gl = t.GL;
        if ((!ps) || (!gl))
            return;
        gl.deleteProgram(ps.P);
        gl.deleteTexture(ps.T);
    }

    /**
     * The live controls of an Effect Weaver effect (iMouse x, y, z, w in [0, 1]): Params.Controls, a missing value is the effect's default
     * (its "// iMouse.x = Name | Description | Default" comment, else 0.5 like Effect Weaver).
     * @returns {number[]} 4 values.
     */
    GetControls() {
        const t = this;
        const c = t.Params.Controls;
        const d = t.Built?.Controls;
        const r = [0.5, 0.5, 0.5, 0.5];
        const ep = t.Params.EffectProps;
        const keys = EffectProgramData.ControlKeys;
        for (let i = 0; i < 4; ++i) {
            //  (a control that is a property of the effect is read from the properties: edited, saved and loaded with the variables)
            const pv = ep ? ep[keys[i]] : undefined;
            const v = ((typeof pv === "number") && isFinite(pv)) ? pv : (Array.isArray(c) ? c[i] : undefined);
            r[i] = ((typeof v === "number") && isFinite(v)) ? Math.min(1, Math.max(0, v)) : (d?.[i] ?? 0.5);
        }
        return r;
    }

    /**
     * The stored live controls (params.Controls, up to 4 values in [0, 1]) as properties of the effect: a control that is a property
     * (effectProps has "iMouseX" .. "iMouseW") and that the stored FxProps do not set, gets the stored control value.
     * @param {object} params - The effect params (Controls, FxProps: object or JSON text).
     * @param {object} effectProps - The validated properties (changed in place).
     * @returns {object} effectProps.
     */
    static ControlsToProps(params, effectProps) {
        const c = params ? params.Controls : null;
        if (!effectProps || !Array.isArray(c))
            return effectProps;
        let raw = null;
        try {
            raw = params.FxProps ? (typeof params.FxProps === "string" ? JSON.parse(params.FxProps) : params.FxProps) : null;
        }
        catch {
        }
        const keys = EffectProgramData.ControlKeys;
        for (let i = 0; i < 4; ++i) {
            const k = keys[i];
            if (!(k in effectProps) || (raw && (typeof raw[k] === "number")))
                continue;
            if ((typeof c[i] === "number") && isFinite(c[i]))
                effectProps[k] = Math.min(1, Math.max(0, c[i]));
        }
        return effectProps;
    }

    /**
     * Sets the live controls of an Effect Weaver effect (no re-compile) and renders when paused.
     * @param {number[]|null} controls - Up to 4 values in [0, 1] (iMouse x, y, z, w), null = the effect's defaults.
     * @returns {void}
     */
    SetControls(controls) {
        const t = this;
        t.Params.Controls = controls;
        //  (the controls that are properties of the effect follow: null = their defaults)
        const ep = t.Params.EffectProps;
        if (ep) {
            const keys = EffectProgramData.ControlKeys;
            const d = t.Built?.Controls;
            for (let i = 0; i < 4; ++i) {
                if (!(keys[i] in ep))
                    continue;
                const v = Array.isArray(controls) ? controls[i] : undefined;
                ep[keys[i]] = ((typeof v === "number") && isFinite(v)) ? Math.min(1, Math.max(0, v)) : (d?.[i] ?? 0.5);
            }
        }
        t.GetRender()();
    }

    /**
     * Testing aid (MediaDebugLoseContext message): forces a WebGL context loss via WEBGL_lose_context and logs a warning.
     * @returns {void}
     */
    DebugLoseContext() {
        const gl = this.GL;
        if (!gl)
            return;
        gl.getExtension("WEBGL_lose_context").loseContext();
        console.warn("Forcefully lost webgl context!");
    }

    /**
     * Compiles ProgramData with Params.EffectProps and the default vertex shader
     * (attribute vec2 position; gl_Position = vec4(position,0,1)). On success: uses the program, resolves the
     * position attribute, builds the Uniform* setters (no-ops for absent uniforms), binds the texture provider
     * (tex on unit 0, texUv, texSize), sets up the vertex attribute, disposes the previous program, stores Program
     * and CompilationTime, and re-renders when called with an abort function (live edit).
     * @param {function():boolean} [abortCheckFn] - Abort check passed to EffectProgramData.Compile.
     * @returns {Promise<boolean|string>} true on success; false on failure (CompilationTime = -3);
     * "Aborted" when aborted (CompilationTime = -2).
     */
    async Compile(abortCheckFn) {
        const t = this;
        t.CompilationTime = -1;
        ++t.CompileCount;
        const signature = t.CompileSignature();
        t.CompiledSignature = null;
        //  The effect's SwHaveImage constant: true with a picture texture (an image, a video, a text), false without one or with a sound
        t.ProgramData.HaveImage = (typeof MediaPlayerTexture !== "undefined") && (t.Texture instanceof MediaPlayerTexture);
        //  SwTransparentImage: the user marked the picture as transparent (Params.TransparentImage), false without a picture
        t.ProgramData.TransparentImage = t.ProgramData.HaveImage && !!t.Params.TransparentImage;
        const program = await t.ProgramData.Compile(t.Params.EffectProps, "attribute vec2 position;void main(){gl_Position=vec4(position, 0, 1);}", abortCheckFn);
        if (!program) {
            t.CompilationTime = -3;
            return false;
        }
        if (program === "Aborted") {
            t.CompilationTime = -2;
            return program;
        }
        const renderUpdate = abortCheckFn ? t.GetRender() : () => { };
        const p = program.Program;
        const gl = t.GL;
        gl.useProgram(p);
        //  A built program (Effect Weaver effect): uniforms like Effect Weaver sets them (iResolution.z = 1, iMouse = the controls, iDate)
        const built = t.ProgramData.Built;
        //  A GLSL ES 1.00 vertex stage reads the corner from effectSaverPosition, a GLSL ES 3.00 one from gl_VertexID (no attribute: location 0 is fed anyway)
        let attrPos = gl.getAttribLocation(p, "position");
        if (attrPos < 0)
            attrPos = gl.getAttribLocation(p, "effectSaverPosition");
        t.AttrPos = attrPos < 0 ? 0 : attrPos;
        //  Time
        const pt = gl.getUniformLocation(p, "time") ?? gl.getUniformLocation(p, "iTime");
        /** Sets time (or iTime) in seconds; no-op when absent. @type {function(number):void} */
        t.UniformTime = pt ? time => gl.uniform1f(pt, time) : time => { };
        //  Time delta
        const ptd = gl.getUniformLocation(p, "iTimeDelta");
        /** Sets iTimeDelta (seconds since the previous frame); no-op when absent. @type {function(number):void} */
        t.UniformTimeDelta = ptd ? timeDelta => gl.uniform1f(ptd, timeDelta) : timeDelta => { };
        //  Resolution
        /**
         * Sets the resolution uniform (no-op when absent).
         * @param {number} w - Backing-store width in pixels.
         * @param {number} h - Backing-store height in pixels.
         * @returns {void}
         */
        t.UniformResolution = (w, h) => { };
        const pr = gl.getUniformLocation(p, "resolution");
        if (pr)
            /** Sets resolution (vec2). @param {number} w - Width. @param {number} h - Height. */
            t.UniformResolution = (w, h) => gl.uniform2f(pr, w, h);
        const pr3 = gl.getUniformLocation(p, "iResolution");
        const prz = built ? 1 : 0;
        if (pr3)
            /** Sets iResolution (vec3, z = 0, 1 for a built program); takes precedence over resolution. @param {number} w - Width. @param {number} h - Height. */
            t.UniformResolution = (w, h) => gl.uniform3f(pr3, w, h, prz);
        //  The pixel scale of a built program (Params.PixelScale, see ShaderParser: effectSaverPixelScale): the effect sees a canvas of 1 / scale of the pixels
        const pps = built ? gl.getUniformLocation(p, "effectSaverPixelScale") : null;
        if (pps) {
            const setRes = t.UniformResolution;
            t.UniformResolution = (w, h) => {
                const s = +t.Params.PixelScale;
                const ps = (s > 0) && isFinite(s) ? s : 1;
                gl.uniform1f(pps, ps);
                setRes(w / ps, h / ps);
            };
        }
        //  Frame rate
        const pfr = gl.getUniformLocation(p, "iFrameRate");
        /** Sets iTimeDelta and iFrameRate from the seconds since the previous frame; no-op when absent. @type {function(number):void} */
        const setTimeDelta = t.UniformTimeDelta;
        t.UniformTimeDelta = pfr ? timeDelta => {
            setTimeDelta(timeDelta);
            gl.uniform1f(pfr, timeDelta > 0 ? 1 / timeDelta : 60);
        } : setTimeDelta;
        //  Frame
        const pf = gl.getUniformLocation(p, "iFrame");
        /** Sets iFrame (frame index); no-op when absent. @type {function(number):void} */
        t.UniformFrameIndex = pf ? frameIndex => gl.uniform1i(pf, frameIndex) : frameIndex => { };
        //  Date
        const pd = gl.getUniformLocation(p, "iDate");
        /** Sets iDate = (year, month 1-12, day, seconds of day), for a built program like Effect Weaver / ShaderToy (month 0-11, seconds with fraction); no-op when absent. @type {function(Date):void} */
        t.UniformDate = pd ? (built
            ? date => gl.uniform4f(pd, date.getFullYear(), date.getMonth(), date.getDate(), date.getHours() * 3600 + date.getMinutes() * 60 + date.getSeconds() + date.getMilliseconds() * 0.001)
            : date => gl.uniform4f(pd, date.getFullYear(), date.getMonth() + 1, date.getDate(), date.getSeconds() + date.getMinutes() * 60 + date.getHours() * 3600)) : date => { };
        //  Mouse
        const pm = gl.getUniformLocation(p, "mouse");
        const pm2 = gl.getUniformLocation(p, "iMouse");
        /**
         * Sets mouse (vec2) and/or iMouse (vec4, zw = 0) when present.
         * A built program (Effect Weaver effect) gets its controls in iMouse instead (see GetControls).
         * @param {number} x - Mouse x.
         * @param {number} y - Mouse y.
         * @returns {void}
         */
        t.UniformMouse = (x, y) => {
            if (pm)
                gl.uniform2f(pm, x, y);
            if (pm2) {
                if (built) {
                    const c = t.GetControls();
                    gl.uniform4f(pm2, c[0], c[1], c[2], c[3]);
                }
                else
                    gl.uniform4f(pm2, x, y, 0, 0);
            }
        };
        //  Scroll
        const sc = gl.getUniformLocation(p, "scroll");
        /**
         * Sets the scroll uniform (no-op when absent).
         * @param {number} x - scrollLeft in px.
         * @param {number} y - scrollTop in px.
         * @param {number} rx - Horizontal scroll ratio.
         * @param {number} ry - Vertical scroll ratio.
         * @returns {void}
         */
        t.UniformScroll = (x, y, rx, ry) => { };
        if (sc)
            /** Sets scroll (vec4 = x, y, rx, ry). @param {number} x - X. @param {number} y - Y. @param {number} rx - X ratio. @param {number} ry - Y ratio. */
            t.UniformScroll = (x, y, rx, ry) => gl.uniform4f(sc, x, y, rx, ry);

        const cd = gl.getUniformLocation(p, "customDark");
        /**
         * Sets the customDark uniform (no-op when absent).
         * @param {number} x - CustomX channel.
         * @param {number} y - CustomY channel.
         * @param {number} z - CustomZ channel.
         * @param {number} isDarkMode - Dark mode 0..1 (smoothed).
         * @returns {void}
         */
        t.UniformCustomDark = (x, y, z, isDarkMode) => { };
        if (cd)
            /** Sets customDark (vec4). @param {number} x - X. @param {number} y - Y. @param {number} z - Z. @param {number} isDarkMode - Dark 0..1. */
            t.UniformCustomDark = (x, y, z, isDarkMode) => gl.uniform4f(cd, x, y, z, isDarkMode);

        t.ApplyTexture(p);
        const pct = gl.getUniformLocation(p, "iChannelTime");
        /** Sets iChannelTime[0] (the time of the texture: the effect time); no-op when absent. @type {function(number):void} */
        t.UniformChannelTime = pct ? time => gl.uniform1f(pct, time) : time => { };
        gl.enableVertexAttribArray(t.AttrPos);
        gl.bindBuffer(gl.ARRAY_BUFFER, t.Pos);
        gl.vertexAttribPointer(t.AttrPos, 2, gl.FLOAT, false, 0, 0);
        if (t.Program)
            t.Program.Dispose();
        t.Program = program;
        t.CompiledSignature = signature;
        t.CompilationTime = program.CompilationTime;
        if (abortCheckFn)
            t.GetRender()();
        return true;
    }


    /**
     * Initializes GL and compiles the effect from Src (called by Cache and again by Validate after context loss).
     * Steps: InitGL; parse Src into ProgramData (EffectProgramData); log defaults if ShowVars; cache the texture
     * provider (when it returns a size: resize the canvas CSS size, Width/Height and Params.Width/Height, and set
     * Params.AdaptiveSize = false); validate FxProps into Params.EffectProps (deleted if the effect has no
     * parameters) and expose ScriptMember/ScriptTypeInfo; Compile; disable depth/blend; set the clear color
     * (transparent or opaque green); Cached = true; render once if attached; install a ResizeObserver that stores
     * ClientWidth/ClientHeight and re-renders; resolve ScrollElement; with MouseId/MouseEnable install a
     * mousemove listener and RemoveMouseListener.
     * @returns {Promise<false|undefined>} false when compilation failed, otherwise undefined.
     */
    async Create() {

        const t = this;
        const e = t.Element;
        const props = t.Params;
        const c = t.Url;

        //  An Effect Weaver effect (Ew snippets, a vertex stage, iMouse controls) is built by the server the way Effect Weaver builds it,
        //  for WebGL2 (GLSL ES 3.00) when available; without the server api it is compiled as is (as before)
        const ew = EffectProgramData.NeedsBuild(t.Src);
        //  WebGL 2 whenever the browser has it; a raw GLSL ES 1.00 shader that uses WebGL 1 extensions (derivatives, texture lod)
        //  keeps WebGL 1, those extension directives don't compile in WebGL 2
        const src = typeof t.Src === "string" ? t.Src : "";
        //  (a ShaderToy shader that uses GLSL ES 3.00 functions is compiled as GLSL ES 3.00: WebGL 2, its derivatives are core)
        const gl1Only = (!ew) && (!/^\s*#version\s+300/m.test(src)) && (!EffectProgramData.NeedsEs3(src)) && /#extension|\b(dFdx|dFdy|fwidth|texture2DLod(EXT)?)\b/.test(src);
        t.InitGL(!gl1Only);

        const gl = t.GL;

        //  The still of an Effect Weaver effect (a .jpg / .png next to the .glsl) is shown while the effect compiles (loaded meanwhile)
        const posterLoad = (ew && (props.Poster !== false) && (!t.NoPoster)) ? (t.PosterImage ? Promise.resolve(t.PosterImage) : MediaPlayerEffect.LoadPoster(c)) : null;

        const built = ew ? await MediaPlayerEffect.BuildEffect(t.Src, c, (typeof WebGL2RenderingContext !== "undefined") && (gl instanceof WebGL2RenderingContext), !!props.Transparent) : null;
        t.Built = built;
        const programData = new EffectProgramData(gl, built ? built.Program : t.Src, c, built || false);
        const p = t.Params;
        t.ProgramData = programData;

        if (p.ShowVars) {
            const pp = programData.ScriptTypeInfo;
            if (pp) {
                console.log("Default effect parameters:");
                try {
                    console.log(JSON.stringify(JSON.parse(pp.Default), null, "    "));
                }
                catch {
                    console.log(pp.Default);
                }
            }
        }

        //  Load / create texture, may change FxProps

        const tex = t.Texture;
        if (tex) {
            let newSize = await tex.Cache(programData.HaveLod);
            //  The texture knows its size now: its crop (the media params of the image / text) can be computed
            if (tex.ApplyClip) {
                tex.ApplyClip();
                t.ApplyTextue = true;
            }
            //  A picture drawn by its effect (an image, a video: KeepAspect) at the effect's own size (EffectSizeFromImage false) keeps the
            //  shape of the picture: the picture fitted into the effect's Width x Height (not stretched to it or to the view)
            if (!newSize && tex.KeepAspect)
                newSize = MediaPlayerEffect.FitAspect(tex.Width, tex.Height, p.Width || t.Width, p.Height || t.Height);
            if (newSize) {
                const w = newSize[0];
                const h = newSize[1];
                if ((t.Width != w) || (t.Height != h)) {
                    e.style.width = w + "px";
                    e.style.height = h + "px";
                    t.Width = w;
                    t.Height = h;
                    p.Width = w;
                    p.Height = h;
                }
                //  (also when the picture has the default size, ex: 1920 x 1080: an adaptive effect fills the view and stretches the picture)
                p.AdaptiveSize = false;
            }
        }


        let fxProps = props.FxProps;
        if (typeof fxProps === "object")
            fxProps = JSON.stringify(fxProps);
        fxProps = programData.ValidateVars(fxProps);
        if (fxProps) {
            props.EffectProps = JSON.parse(fxProps);
            //  The live controls are properties too ("iMouseX" .. "iMouseW", see EffectProgramData): a stored Params.Controls value is used
            //  for a control that FxProps does not set (media saved before the controls were properties)
            MediaPlayerEffect.ControlsToProps(props, props.EffectProps);
            t.ScriptMember = programData.ScriptMember;
            t.ScriptTypeInfo = programData.ScriptTypeInfo;
        }
        else {
            delete props.EffectProps;
            t.ScriptMember = null;
            t.ScriptTypeInfo = null;
        }



        /**
         * Compiles the effect.
         * @returns {Promise<boolean>} True when the program is ready.
         */
        const compile = async () => {
            if (await t.Compile())
                return true;
            //  Like Effect Weaver: a GLSL ES 3.00 build that fails is built again for GLSL ES 1.00 (some effects redefine built in functions etc)
            const built1 = built?.Es3 ? await MediaPlayerEffect.BuildEffect(t.Src, c, false, !!props.Transparent) : null;
            if ((!built1) || (built1.Program === built.Program))
                return false;
            t.Built = built1;
            t.ProgramData = new EffectProgramData(gl, built1.Program, c, built1);
            return !!(await t.Compile());
        };
        const poster = posterLoad ? await posterLoad : null;
        if (poster && t.InitPoster(poster)) {
            //  The still is the first frame (the player counts as loaded), the effect cross-fades in when it is compiled (a big effect
            //  takes seconds); an effect that fails keeps the still
            t.FirstFrame = (async () => {
                const ok = await compile();
                if (ok && t.GL) {
                    t.PosterFade = performance.now();
                    t.Rendered = false;
                    t.GetRender()();
                }
                return ok;
            })();
        }
        else if (!await compile())
            return false;

        gl.disable(gl.DEPTH_TEST);
        gl.disable(gl.BLEND);
        if (props.Transparent)
            gl.clearColor(0.0, 0.0, 0.0, 0.0);
        else
            gl.clearColor(0.0, 0.5, 0.0, 1.0);
        gl.clearDepth(1.0);

        t.Cached = true;

        if (MediaPlayerTools.IsAttached(t.Element))
            MediaPlayerEffect.render(t);

        t.ResizeObserver = new ResizeObserver(() => {
            t.ClientWidth = e.clientWidth;
            t.ClientHeight = e.clientHeight;
            t.GetRender()();
        }); 
        t.ResizeObserver.observe(e);
        t.ClientWidth = e.clientWidth;
        t.ClientHeight = e.clientHeight;

        t.ScrollElement = MediaPlayerEffect.GetElementFromId(props.ScrollId);

        if (props.MouseId || props.MouseEnable) {

            const mouseElement = MediaPlayerEffect.GetElementFromId(props.MouseId);
            /**
             * mousemove handler: stores the client coordinates in MouseX/MouseY (fed to the mouse uniforms by render).
             * @param {MouseEvent} ev - Mouse event.
             * @returns {void}
             */
            function OnMouseMove(ev) {
                t.MouseX = ev.clientX;
                t.MouseY = ev.clientY;
            }
            mouseElement.addEventListener("mousemove", OnMouseMove);
            /**
             * Removes the mousemove listener installed by Create (called by OnDispose).
             * @returns {void}
             */
            t.RemoveMouseListener = () => mouseElement.removeEventListener("mousemove", OnMouseMove);
        }

    }



    /**
     * Loads the effect: fetches the .glsl source (mode "cors"), stores Etag and Src, runs Create and completes
     * through MediaPlayerTools.OnCacheComplete.
     * @param {boolean} [keepHidden] - Passed to OnCacheComplete (keep the element hidden after loading).
     * @returns {Promise<boolean>} false when the fetch status is not 200 (a warning is logged), else the
     * OnCacheComplete result.
     */
    async Cache(keepHidden) {
        const t = this;
        const c = t.Url;
        //  The sound / video of the effect (FollowMedia) first: its texture reads its analyser / its frames
        const media = t.Media;
        if (media && (!media.Cached) && (!await media.Cache(true))) {
            console.warn("Failed to load the media \"" + media.Url + "\" of effect \"" + c + "\"");
            return false;
        }
        const r = new Request(c, {
            method: "GET",
            mode: "cors",
            cache: "default",
        });
        const res = await fetch(r);
        //const contentType = res.headers.get('Content-Type');
        if (res.status != 200) {
            console.warn("Failed to load effect \"" + c + "\"");
            return false;
        }
        t.Etag = res.headers.get("etag");
        //const contentType = res.headers.get('Content-Type');


        t.Src = await res.text();


        await t.Create();

        return MediaPlayerTools.OnCacheComplete(this, keepHidden);
    }

    /**
     * The size of a picture fitted into a box (its aspect kept, as large as fits).
     * @param {number} pw - Picture width.
     * @param {number} ph - Picture height.
     * @param {number} bw - Box width.
     * @param {number} bh - Box height.
     * @returns {number[]|null} [width, height] (at least 1 x 1), null without a picture size or a box.
     */
    static FitAspect(pw, ph, bw, bh) {
        if (!(pw > 0) || !(ph > 0) || !(bw > 0) || !(bh > 0))
            return null;
        const s = Math.min(bw / pw, bh / ph);
        return [Math.max(1, Math.round(pw * s)), Math.max(1, Math.round(ph * s))];
    }

    /**
     * Adapts the global DpiScale to a measured draw time: halves it (min 0.125) when timeElapsed > max, doubles
     * it (max 1) when timeElapsed < min. On change logs it and persists it to
     * localStorage["SysWeaver.Media.EffectDpiScale"].
     * @param {number} timeElapsed - Measured draw time in ms.
     * @param {number} max - Upper threshold in ms.
     * @param {number} min - Lower threshold in ms.
     * @returns {void}
     */
    static AdjustDpi(timeElapsed, max, min) {
        const oldDpi = MediaPlayerEffect.DpiScale;
        let newDpi = oldDpi;
        if (timeElapsed > max) {
            newDpi *= 0.5;
            if (newDpi < 0.125)
                newDpi = 0.125;
        }
        if (timeElapsed < min) {
            newDpi *= 2;
            if (newDpi > 1)
                newDpi = 1;
        }
        if (newDpi === oldDpi)
            return;
        console.log("Dpi Scale changed to: " + newDpi);
        MediaPlayerEffect.DpiScale = newDpi;
        localStorage.setItem("SysWeaver.Media.EffectDpiScale", "" + newDpi);
    }

    /**
     * Accumulates a frame-time measurement: keeps the minimum in TotalTime; every 32 measurements (every call
     * when Static) publishes it in AvgDrawTimeMs, calls AdjustDpi when Params.DpiAdjust (from the 2nd
     * publication on), logs every 8th publication when window.ShaderDebug, and resets the window.
     * @param {number} timeElapsed - Draw time in ms (ignored when <= 0).
     * @param {number} max - Upper threshold for AdjustDpi.
     * @param {number} min - Lower threshold for AdjustDpi.
     * @returns {void}
     */
    AccTime(timeElapsed, max, min) {
        if (timeElapsed <= 0)
            return;
        const t = this;
        const p = t.Params;
        let tot = t.TotalTime;
        if (timeElapsed < tot)
            tot = timeElapsed;
        const c = t.MeasureCount + 1;
        t.TotalTime = tot;
        t.MeasureCount = c;
        if ((c & 31) !== 0)
            if (!p.Static)
                return;
        t.AvgDrawTimeMs = tot;
        const pc = t.PrintCounter + 1;
        if (p.DpiAdjust)
            if (pc > 1)
                MediaPlayerEffect.AdjustDpi(t.AvgDrawTimeMs, max, min);
        t.PrintCounter = pc;
        if (window.ShaderDebug && ((pc & 7) === 0))
            console.log(t.Url + " - Average draw time: " + t.AvgDrawTimeMs + " ms [" + c + " measurements");
        t.MeasureCount = 0;
        t.TotalTime = 100000000000.0;
    }

    /** @type {HTMLElement|null} Element whose scroll position feeds the scroll uniform (set by Create). */
    ScrollElement = null;
    /** @type {number} The number of frames drawn (the statistics compute the frame rate from it). */
    Frames = 0;
    /** @type {{Program:string, Es3:boolean, Vertex:boolean, Controls:number[], ControlNames:string[]}|null} The server build of an Effect Weaver effect (set by Create), null for other effects. */
    Built = null;
    /** @type {object|null} The GL objects of the still shown while the effect compiles (InitPoster), null when none / after the cross-fade. */
    PosterGL = null;
    /** @type {HTMLImageElement|null} The still (kept for a context restore). */
    PosterImage = null;
    /** @type {number} performance.now() when the cross-fade from the still started, 0 = none. */
    PosterFade = 0;
    /** @type {boolean} Never show the still (GetImage: the image of the effect itself). */
    NoPoster = false;
    /** @type {Promise<boolean>|null} Resolves when the effect compiled after its still was shown (see WhenReady), null without a still. */
    FirstFrame = null;
    /** @type {number} Last mouse client x (set by OnMouseMove). */
    MouseX = 0.5;
    /** @type {number} Last mouse client y (set by OnMouseMove). */
    MouseY = 0.5;

    /**
     * Optional hook called before each draw, e.g. by mediaView/textEffect.js to upload extra uniforms.
     * @type {function(WebGLRenderingContext, MediaPlayerEffect):void|null}
     */
    OnRender = null;

    /** @type {Date} Fixed iDate value used when Params.Speed <= 0. */
    static ZeroDate = new Date("2001-01-01T11:37:42Z");

    /**
     * Draws one frame of player t (no-op without a Program).
     * With animTime (requestAnimationFrame timestamp) the time is computed from RenderTime/ResumeTime and the GPU
     * timer query is used. Computes the backing-store size (adaptive: client size x devicePixelRatio (min 0.25)
     * x Params.DpiScale x global DpiScale (when DpiAdjust and not Static); else Width/Height x DpiScale; LimitSize
     * clamps), resizes the canvas, skips repeated Static frames and invisible canvases (checkVisibility), sets
     * the viewport and all uniforms, re-applies the texture when ApplyTextue (plus WrapU / WrapV-or-WrapY repeat), calls
     * OnRender, draws and feeds AccTime (GPU query thresholds 12/2 ms, else CPU frame delta 35/17 ms).
     * The scroll ratios are computed as scrollLeft / Math.max(1.0, scrollWidth) (and likewise for Y), i.e. the
     * scroll position relative to the scrollable content size, guarded against division by zero.
     * @param {MediaPlayerEffect} t - The player.
     * @param {number} [animTime] - Animation timestamp in ms; undefined for a single (paused) render.
     * @returns {void}
     */
    static render(t, animTime) {
        //  (before the program is compiled: the still, if there is one)
        if ((!t.Program) && (!t.PosterGL))
            return;
        let time = t.CurrentPosition;
        const isRunning = typeof animTime !== "undefined";
        const pq = isRunning ? t.Query : null;
        const media = t.Media;
        if (media) {
            //  The time of the sound / video; between its (coarse) position updates it runs on with the frame clock (at most 0.25 s: a
            //  stalled media stops the effect too)
            const mp = media.GetPos();
            const now = isRunning ? animTime : performance.now();
            if (mp !== t.MediaPos) {
                //  A loop (the media went back by itself, not a seek / stop): the effect's clock runs on from where it was (LoopOffset), so the
                //  effect doesn't jump back to its start with the media; the time line stays the media's
                if (t.MediaSeeked)
                    t.MediaSeeked = false;
                else if (media.Looping && (typeof t.MediaPos === "number") && (mp < t.MediaPos - 0.05) && (typeof t.EffectClock === "number"))
                    t.LoopOffset = t.EffectClock - mp;
                t.MediaPos = mp;
                t.MediaAt = now;
            }
            time = mp + ((isRunning && !media.Paused) ? Math.min(0.25, Math.max(0, now - t.MediaAt) * 0.001 * (media.Rate || 1)) : 0);
        }
        else if (isRunning) {
            if (typeof t.RenderTime === "undefined")
                t.RenderTime = animTime;
            time = (animTime - t.RenderTime) * 0.001 * (t.Rate || 1) + t.ResumeTime;
        }
        t.CurrentPosition = time;
        //  The effect's own clock (iTime): the media time plus the time of the loops before (a sound / video that loops), else the time
        const clock = media ? time + t.LoopOffset : time;
        t.EffectClock = clock;

        const e = t.Element;
        const p = t.Params;
        let dpi = window.devicePixelRatio;
        if (dpi <= 0.25)
            dpi = 0.25;
        let dpiS = p.DpiScale;
        if (p.DpiAdjust && (!p.Static))
            dpiS *= MediaPlayerEffect.DpiScale;
        dpi *= dpiS;
        const adaptive = p.AdaptiveSize;
        let w = Math.round(adaptive ? (t.ClientWidth * dpi) : (p.Width * dpiS)) | 0;
        let h = Math.round(adaptive ? (t.ClientHeight * dpi) : (p.Height * dpiS)) | 0;
        if (p.LimitSize) {
            const max = Math.max(p.Width, p.Height);
            const min = Math.min(p.Width, p.Height);
            const ow = w;
            const oh = h;
            if (w > h) {
                if (w > max) {
                    h = Math.round(max * oh / ow) | 0;
                    w = max;
                }
                if (h > min) {
                    w = Math.round(min * ow / oh) | 0;
                    h = min;
                }
            } else {
                if (w > min) {
                    h = Math.round(min * oh / ow) | 0;
                    w = min;
                }
                if (h > max) {
                    w = Math.round(max * ow / oh) | 0;
                    h = max;
                }
            }
        }
        if ((e.width !== w) || (e.height !== h)) {
            e.width = w;
            e.height = h;
            t.Rendered = false;
            //  Another size takes another time: a new measurement (the published one stays until the next is ready)
            t.MeasureCount = 0;
            t.TotalTime = 100000000000.0;
        }
        if (p.Static) {
            if (t.Rendered)
                if ((!t.Query) || (t.MeasureCount > 1))
                    return;
            //t.CurrentPosition = 0;
            //time = 0;
        }
        //  (an invisible element draws nothing: a Static effect is only marked rendered once a frame was drawn while visible,
        //  else a still drawn while the page fades in from opacity 0 stays blank)
        if (!t.Element.checkVisibility(
            {
                opacityProperty: true,
                visibilityProperty: true,
            })) {
            return;
        }
        t.Rendered = true;
        //console.log("Render: " + t.Url + " @ " + time);

        const gl = t.GL;
        gl.viewport(0, 0, w, h);
        if (!t.Program) {
            t.DrawPoster(1, w, h);
            return;
        }
        //  (iTime: the effect's clock, it runs on over the loops of its media; iChannelTime below stays the media time)
        const fxTime = clock * p.Speed + p.Offset;
        t.UniformTime(fxTime);
        //  The effect time since the previous frame (a frame at 60 fps for the first one / a jump back)
        const prevFxTime = t.PrevFxTime;
        t.PrevFxTime = fxTime;
        const timeDelta = (typeof prevFxTime === "number") && (fxTime > prevFxTime) ? fxTime - prevFxTime : 1 / 60;
        t.UniformTimeDelta(timeDelta);
        t.UniformResolution(w, h);


        let scrollX = 0.0;
        let scrollY = 0.0;
        let scrollRX = 0.0;
        let scrollRY = 0.0;
        const scrollElement = t.ScrollElement;
        if (scrollElement) {
            const x = scrollElement.scrollLeft;
            const y = scrollElement.scrollTop;
            scrollX = x * dpi;
            scrollY = y * dpi;
            scrollRX = x / Math.max(1.0, scrollElement.scrollWidth);
            scrollRY = y / Math.max(1.0, scrollElement.scrollHeight);
        }
        t.UniformScroll(scrollX, scrollY, scrollRX, scrollRY);
        t.UniformMouse(t.MouseX * dpi, t.MouseY * dpi);
        t.UniformFrameIndex(t.FrameIndex);
		const darkMode = t.SmoothDark ? t.SmoothDark.ValueAt() : (t.IsDarkMode ? 1.0 : 0.0);
		const customX = t.CustomX.Get();
		const customY = t.CustomY.Get();
		const customZ = t.CustomZ.Get();
        t.UniformCustomDark(customX, customY, customZ, darkMode);
        ++t.FrameIndex;
		
        if (t.ApplyTextue) {
            t.ApplyTextue = false;
            if (t.ApplyTexture(t.Program.Program)) {
                if (p.WrapU)
                    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.REPEAT);
                if (p.WrapV || p.WrapY)
                    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.REPEAT);
            }
        }
        //  A texture that changes every frame (the sound)
        const ftex = t.Texture;
        if (ftex && ftex.Update) {
            gl.activeTexture(gl.TEXTURE0);
            ftex.Update();
        }
        t.UniformChannelTime(time);
        const date = p.Speed > 0 ? new Date() : MediaPlayerEffect.ZeroDate;
        t.UniformDate(date);
        /**
         * Draws the fullscreen triangle (3 vertices).
         * @returns {void}
         */
        const draw = () => {
            gl.drawArrays(gl.TRIANGLES, 0, 3);
            //  (the statistics compute the frame rate from it)
            ++t.Frames;
        };

        const onr = t.OnRender;
        if (onr)
            onr(gl, t);
        if (pq) {
            const ext = pq.E;
            const query = pq.Q;
            if (!pq.IsQ) {
                //  New perf query (WebGL 2: the context's queries, WebGL 1: the extension's)
                if (pq.Gl2)
                    gl.beginQuery(ext.TIME_ELAPSED_EXT, query);
                else
                    ext.beginQueryEXT(ext.TIME_ELAPSED_EXT, query);
                draw();
                if (pq.Gl2)
                    gl.endQuery(ext.TIME_ELAPSED_EXT);
                else
                    ext.endQueryEXT(ext.TIME_ELAPSED_EXT);
                pq.IsQ = true;
            } else {
                //  Waiting for previous result to be available
                draw();
                const available = pq.Gl2 ? gl.getQueryParameter(query, gl.QUERY_RESULT_AVAILABLE) : ext.getQueryObjectEXT(query, ext.QUERY_RESULT_AVAILABLE_EXT);
                const disjoint = gl.getParameter(ext.GPU_DISJOINT_EXT);
                if (available) {
                    //  A disjoint result (the GPU changed clocks / power state, ex: going full screen) is dropped, the next query starts (it
                    //  waited forever before: the GPU time froze)
                    if (!disjoint) {
                        const ns = pq.Gl2 ? gl.getQueryParameter(query, gl.QUERY_RESULT) : ext.getQueryObjectEXT(query, ext.QUERY_RESULT_EXT);
                        t.AccTime(ns / 1000000, 12, 2);
                    }
                    pq.IsQ = false;
                }
            }
        } else {
            //  No perf query
            const ts = performance.now();
            let pt = t.PrevTime;
            if (pt) {
                const timeElapsed = ts - pt;
                t.AccTime(timeElapsed, 35, 17);
            }
            t.PrevTime = ts;
            draw();
        }
        //  The cross-fade from the still to the effect (frames of its own when the effect is paused / static)
        const fade = t.PosterFade;
        if (fade && t.PosterGL) {
            const k = (performance.now() - fade) / MediaPlayerEffect.PosterFadeMs;
            if (k >= 1)
                t.ReleasePoster();
            else {
                t.DrawPoster(1 - k, w, h);
                if (((!isRunning) || p.Static) && (!t.FadeFrame))
                    t.FadeFrame = requestAnimationFrame(() => {
                        t.FadeFrame = 0;
                        if (t.IsAnimating && (!p.Static))
                            return;
                        t.Rendered = false;
                        MediaPlayerEffect.render(t);
                    });
            }
        }
    }

    /**
     * Recovers from a missing or lost WebGL context: ReleaseGL, replace the canvas in the DOM by a cloneNode()
     * copy (a canvas can't get a new context after loss) and re-run Create. No-op when the context is fine.
     * @returns {Promise<void>}
     */
    async Validate() {
        const t = this;
        const gl = t.GL;
        if (gl && (!gl.isContextLost()))
            return;
        //  The effect never loaded (a missing / failed file, Cache returned false): nothing to rebuild (Play / Show of a failed effect)
        if (typeof t.Src !== "string")
            return;
        const e = t.Element;
        t.ReleaseGL();
        const ne = e.cloneNode();
        if (e.parentNode)
            e.parentNode.replaceChild(ne, e);
        t.Element = ne;
        await t.Create();
    }


    /**
     * Starts/resumes the render loop (no-op when not paused): Validate, unpause, ResumeTime = CurrentPosition,
     * reset RenderTime and counters; unless an already rendered Static effect, sets IsAnimating and starts the
     * requestAnimationFrame loop.
     * @returns {Promise<void>}
     */
    async Play() {
        const t = this;
        if (!t.Paused)
            return;
        await t.Validate();
        t.Paused = false;
        t.ResumeTime = t.CurrentPosition;
        delete t.RenderTime;
        t.ResetCounters();
        if (t.Params.Static && t.Rendered)
            return;
        t.IsAnimating = true;
        /**
         * One animation step: renders and re-schedules itself with requestAnimationFrame until paused (or the
         * Static frame is done), then clears IsAnimating.
         * @param {number} [animTime] - rAF timestamp (undefined on the first, direct call).
         * @returns {void}
         */
        function renderFrame(animTime) {
            MediaPlayerEffect.render(t, animTime);
            if (t.Paused || (t.Params.Static && t.Rendered)) {
                t.IsAnimating = false;
            } else {
                window.requestAnimationFrame(renderFrame);
            }
        }
        renderFrame();
    }

    /**
     * Pauses: sets Paused; the render loop stops on its next frame.
     * @returns {Promise<void>}
     */
    async Pause() {
        const t = this;
        if (t.Paused)
            return;
        t.Paused = true;
    }

    /**
     * Stops (no-op when already paused at position 0): pauses, waits for the loop to end, CurrentPosition = 0,
     * Validate and renders one frame.
     * @returns {Promise<void>}
     */
    async Stop() {
        const t = this;
        if (t.Paused && (t.CurrentPosition <= 0))
            return;
        t.Paused = true;
        while (t.IsAnimating)
            await MediaPlayerTools.delay(1);
        t.CurrentPosition = 0;
        await t.Validate();
        MediaPlayerEffect.render(t);
    }

    /**
     * @returns {number} Current effect time in seconds (before Speed/Offset are applied).
     */
    GetPos() {
        return this.CurrentPosition;
    }

    /**
     * The playback speed of the clock (1 = normal; Params.Speed still scales the effect time on top of it).
     * @type {number}
     */
    Rate = 1;

    /**
     * The fastest speed SetRate takes.
     * @type {number}
     */
    MaxRate = 100;

    /**
     * Set the playback speed: the position goes on from where it is, at the new speed (ResumeTime / RenderTime are rebased).
     * @param {number} rate The speed, 1 = normal (clamped to 0.01..MaxRate).
     * @returns {Promise<void>}
     */
    async SetRate(rate) {
        const t = this;
        const r = Math.max(0.01, Math.min(t.MaxRate, rate || 1));
        if (!t.Paused) {
            t.ResumeTime = t.CurrentPosition;
            delete t.RenderTime;
        }
        t.Rate = r;
    }

    /**
     * Seeks to a time. Paused: sets the position, Validate and renders one frame. Playing: moves
     * ResumeTime by time - CurrentPosition and sets CurrentPosition = time (the next frame recomputes the time).
     * @param {number} time - Target time in seconds.
     * @returns {Promise<null|undefined>} null for a negative time, otherwise undefined.
     */
    async Seek(time) {
        if (time < 0)
            return null;
        const t = this;
        if (t.Paused) {
            t.CurrentPosition = time;
            t.Rendered = false;
            await t.Validate();
            MediaPlayerEffect.render(t);
        } else {
            //  The time is (now - RenderTime) + ResumeTime: move the offset by the jump (it was set to the jump, which is
            //  wrong once ResumeTime is not 0, ex: after a pause or an earlier seek)
            t.ResumeTime += (time - t.CurrentPosition);
            t.CurrentPosition = time;
            t.Rendered = false;
        }

    }


}



/**
 * Texture provider for an image, created by the createTextureFn passed from MediaPlayer.Create
 * (Image + Effect) to MediaPlayerEffect, which calls it from InitGL. The provider interface and the upload are those of
 * MediaPlayerTexture (media_player_tools.js, shared with MediaPlayerTextTexture); only the way the picture is loaded differs.
 * Extra instance field: Image (the loaded <img>).
 */
class MediaPlayerImageTexture extends MediaPlayerTexture {

    /**
     * @param {WebGLRenderingContext|WebGL2RenderingContext} gl - Effect context.
     * @param {MediaPlayerParamsImage|object} params - The outer image params (Crop, EffectSizeFromImage, EffectParams...).
     * @param {string} url - Image URL.
     */
    constructor(gl, params, url) {
        //  The image defaults under the given params (a share link leaves out defaults, ex: EffectSizeFromImage = true, which keeps
        //  the shape of the picture), as the text texture does
        super(gl, typeof MediaPlayerParamsImage === "function" ? Object.assign(new MediaPlayerParamsImage(), params) : params, url);
    }

    /**
     * Loads the image (MediaPlayerTools.waitEvent2), stores it in Image and uploads it (MediaPlayerTexture.Upload: Width / Height,
     * mipmaps when haveLod or Params.EffectParams.MipMap); an svg (IsSvg) is uploaded as a canvas (SvgPicture).
     * @param {boolean} haveLod - The effect uses texture2DLod.
     * @returns {Promise<Array<number>|null|false>} [w,h] when Params.EffectSizeFromImage, null otherwise,
     * false if the image failed to load.
     */
    async Cache(haveLod) {
        const t = this;
        const image = new Image();
        //  A picture of another site is only usable as a texture with CORS (else WebGL refuses the tainted picture): asked for, so a
        //  site that allows it works; one that doesn't fails to load here ("cross-origin", the thumbnail service then proxies it)
        let cross = false;
        try {
            const u = new URL(t.Url, document.baseURI);
            cross = /^https?:$/.test(u.protocol) && u.origin !== location.origin;
        }
        catch {
            cross = false;
        }
        if (cross)
            image.crossOrigin = "anonymous";
        const res = await MediaPlayerTools.waitEvent2(image, "load", "error", () => image.src = t.Url);
        if (res.type == "error") {
            if (cross)
                throw new Error("The picture " + t.Url + " can't be used: its site doesn't allow other sites to use it (cross-origin, CORS)");
            return false;
        }
        t.Image = image;
        if (!MediaPlayerImageTexture.IsSvg(t.Url))
            return t.Upload(image, haveLod);
        //  An svg is drawn on a canvas first: WebGL can't upload an svg without a width and height of its own ("bad image data", an empty
        //  texture: the effect draws black), and the minifiers (SvgOpt, SvgTransformer) remove them when there is a view box. As the
        //  Effect Weaver editor does (EwMedia.Picture): the longest side SvgSize, the aspect of the svg. The effect's size from the image
        //  (EffectSizeFromImage) stays the size the svg has as a picture (MediaPlayerImage)
        const size = t.Upload(MediaPlayerImageTexture.SvgPicture(t.GL, image), haveLod);
        return size ? [image.naturalWidth, image.naturalHeight] : size;
    }

    /** @type {number} The longest side (pixels) of an svg drawn as a texture (as EwMedia.SvgSize of the Effect Weaver editor). */
    static SvgSize = 2048;

    /**
     * Tests if a url is an svg: a path ending with ".svg" (any query / fragment), or an "image/svg+xml" data url.
     * @param {string} url - The image url.
     * @returns {boolean} True for an svg.
     */
    static IsSvg(url) {
        if (typeof url !== "string")
            return false;
        if (/^data:image\/svg\+xml[;,]/i.test(url))
            return true;
        try {
            return /\.svg$/i.test(new URL(url, document.baseURI).pathname);
        }
        catch {
            return false;
        }
    }

    /**
     * Draws a loaded svg on a canvas with the aspect of the svg (naturalWidth / naturalHeight, the browser's default size when the svg
     * has none) and the longest side SvgSize (at most the max texture size).
     * @param {WebGLRenderingContext|WebGL2RenderingContext} gl - The effect's GL context (max texture size).
     * @param {HTMLImageElement} image - The loaded svg.
     * @returns {HTMLCanvasElement} The picture.
     */
    static SvgPicture(gl, image) {
        const iw = image.naturalWidth || 0;
        const ih = image.naturalHeight || 0;
        const a = (iw > 0) && (ih > 0) ? iw / ih : 1;
        const s = Math.min(MediaPlayerImageTexture.SvgSize, gl.getParameter(gl.MAX_TEXTURE_SIZE) || 2048);
        const c = document.createElement("canvas");
        c.width = Math.max(1, a >= 1 ? s : Math.round(s * a));
        c.height = Math.max(1, a >= 1 ? Math.round(s / a) : s);
        const g = c.getContext("2d");
        g.imageSmoothingQuality = "high";
        g.drawImage(image, 0, 0, c.width, c.height);
        return c;
    }
}

/** Publish the classes of this file under the new namespace Sw.Media (the global class names stay the public legacy API). */
(function () {
    "use strict";
    const Sw = window.Sw = window.Sw || {};
    const m = Sw.Media = Sw.Media || {};
    m.MediaPlayerParamsEffect = MediaPlayerParamsEffect;
    m.MediaPlayerEffect = MediaPlayerEffect;
    m.MediaPlayerImageTexture = MediaPlayerImageTexture;
})();
