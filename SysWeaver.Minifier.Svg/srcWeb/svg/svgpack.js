/**
 * @file svgpack.js - decoder of SvgPack bundles (.svgBin files, made by SysWeaver.Minifier.SvgPackBundle or the SvgPack tool): many svg files in one binary file,
 * Brotli compressed as a whole. Served at svg/svgpack.js by SysWeaver.Minifier.SvgPackService.
 *
 * The browser must decompress the bundle: serve it with "Content-Encoding: br" (with the SysWeaver http server: name the file "icons.svgBin.br",
 * it's served at "icons.svgBin" with that header).
 *
 * Usage:
 *   const archive = await SvgPack.load("icons.svgBin");        // fetch and decode
 *   img.src = archive.url("flags/se.svg");                     // object url of an image/svg+xml blob
 *   ctx.drawImage(await archive.image("flags/se.svg"), 0, 0);  // a loaded HTMLImageElement for canvas use
 *   div.innerHTML = archive.text("flags/se.svg");              // the svg text for inlining
 *
 * All integers are plain JavaScript numbers: the format keeps coordinates far below 2^53.
 * The exact numbers of attribute templates can have up to 17 digits, those that don't fit 2^53 are read as BigInt and only formatted as text.
 */
(function (root)
{
    "use strict";

    /** The format version this decoder reads */
    const FormatVersion = 1;

    /** Stream ids (the order of the encoder's stream enum) */
    const S = {
        Struct: 0, Names: 1, Tags: 2, Attrs: 3, StrClass: 4, StrColor: 5, StrOther: 6, Text: 7, PathHdr: 8, Cmd: 9,
        X: 10, Y: 11, CX: 12, CY: 13, Other: 14, Flags: 15, Template: 16, Num: 17, NumDec: 18, Files: 19,
        Copy: 20, ColorRef: 21, EX: 22, EY: 23, Oct: 24, Bits: 25, NumPos: 26, NumSize: 27, NumTransform: 28,
    };

    /** Node kinds of the structure stream */
    const NodeEnd = 0, NodeElement = 1, NodeText = 2, NodeRaw = 3;

    /** Path command bytes of copies of earlier points */
    const CopyForward = 0x80, CopyReverse = 0x81, CopyNextForward = 0x82, CopyNextReverse = 0x83;

    /** The largest integer that is exact as a number */
    const MaxExact = Number.MAX_SAFE_INTEGER;

    /** The most points copied into a point history (the same limit as the C# decoder) */
    const MaxPoints = 1 << 26;

    const NumericAttrs = new Set([
        "x", "y", "width", "height", "cx", "cy", "r", "rx", "ry", "x1", "y1", "x2", "y2", "viewBox", "transform", "gradientTransform", "patternTransform",
        "stroke-width", "offset", "opacity", "fill-opacity", "stroke-opacity", "stop-opacity", "stroke-miterlimit", "font-size", "stroke-dasharray",
        "stroke-dashoffset", "fx", "fy", "dx", "dy", "letter-spacing", "word-spacing", "stdDeviation", "k1", "k2", "k3", "k4", "scale", "rotate",
        "refX", "refY", "markerWidth", "markerHeight", "startOffset", "textLength", "baseFrequency", "numOctaves", "seed", "radius", "values",
    ]);
    const ClassAttrs = new Set(["class", "id", "href", "xlink:href", "clip-path", "mask", "filter", "marker-start", "marker-mid", "marker-end"]);
    const ColorAttrs = new Set(["fill", "stroke", "stop-color", "color", "flood-color", "lighting-color"]);

    /** The number stream of a numeric attribute (when the numbers are split by kind) */
    const NumStreamOf = {
        x: S.NumPos, y: S.NumPos, cx: S.NumPos, cy: S.NumPos, x1: S.NumPos, y1: S.NumPos, x2: S.NumPos, y2: S.NumPos, fx: S.NumPos, fy: S.NumPos, dx: S.NumPos, dy: S.NumPos,
        width: S.NumSize, height: S.NumSize, r: S.NumSize, rx: S.NumSize, ry: S.NumSize, viewBox: S.NumSize,
        transform: S.NumTransform, gradientTransform: S.NumTransform, patternTransform: S.NumTransform,
    };

    /** The argument count of a path command (lower case) */
    const ArgCount = { m: 2, l: 2, t: 2, h: 1, v: 1, c: 6, s: 4, q: 4, a: 7, z: 0 };

    const utf8 = new TextDecoder("utf-8");

    /**
     * Undo the zig zag mapping of a signed value (exact for values below 2^53)
     * @param {number} u The zig zag value
     * @returns {number} The signed value
     */
    function unzigzag(u)
    {
        return (u % 2) === 1 ? -(u + 1) / 2 : u / 2;
    }

    /**
     * A byte stream with variable length integers (LEB128), zig zag signed values and zero terminated utf-8 strings
     */
    class ByteStream
    {
        /**
         * @param {Uint8Array} data The bytes
         * @param {number} pos The first byte
         * @param {number} end The end (exclusive)
         */
        constructor(data, pos, end)
        {
            this.data = data;
            this.pos = pos;
            this.end = end;
        }

        /** @returns {boolean} True if all bytes are read */
        get atEnd() { return this.pos >= this.end; }

        /** @returns {number} The next byte */
        byte()
        {
            if (this.pos >= this.end)
                throw new Error("SvgPack: read past the end of a stream");
            return this.data[this.pos++];
        }

        /** @returns {number} An unsigned value (an error if it isn't exact as a number) */
        varU()
        {
            let v = 0, scale = 1;
            for (;;)
            {
                const b = this.byte();
                v += (b & 0x7f) * scale;
                if (b < 0x80)
                    break;
                scale *= 128;
            }
            if (v > MaxExact)
                throw new Error("SvgPack: value out of range");
            return v;
        }

        /**
         * An unsigned value that may exceed 2^53
         * @returns {number|bigint} A number if exact, else a BigInt
         */
        varUBig()
        {
            const start = this.pos;
            let v = 0, scale = 1, n = 0;
            for (;;)
            {
                const b = this.byte();
                ++n;
                v += (b & 0x7f) * scale;
                if (b < 0x80)
                    break;
                scale *= 128;
            }
            //  Up to 7 bytes (49 bits) is always exact
            if ((n <= 7) || (v <= MaxExact))
                return v;
            let big = 0n, shift = 0n;
            for (let i = start; i < this.pos; ++i)
            {
                big |= BigInt(this.data[i] & 0x7f) << shift;
                shift += 7n;
            }
            return big;
        }

        /** @returns {number} A signed (zig zag) value */
        varS() { return unzigzag(this.varU()); }

        /** @returns {string} A zero terminated utf-8 string */
        str()
        {
            const d = this.data;
            const s = this.pos;
            let p = s;
            while (d[p] !== 0)
                ++p;
            this.pos = p + 1;
            return utf8.decode(d.subarray(s, p));
        }
    }

    /**
     * A stream of values that were stored as byte planes (read like a varint stream)
     */
    class ValueStream
    {
        /** @param {number[]} values The values (zig zag for signed values) */
        constructor(values)
        {
            this.values = values;
            this.pos = 0;
        }

        get atEnd() { return this.pos >= this.values.length; }

        varU()
        {
            if (this.pos >= this.values.length)
                throw new Error("SvgPack: read past the end of a stream");
            return this.values[this.pos++];
        }

        varS() { return unzigzag(this.varU()); }

        byte() { throw new Error("SvgPack: bytes from a value stream"); }

        str() { throw new Error("SvgPack: string from a value stream"); }
    }

    /**
     * Read byte planes back to values
     * @param {Uint8Array} data The blob
     * @param {number} pos The start of the planes
     * @param {number} end The end of the planes
     * @param {number} mode 1: byte count plane then byte planes, 2: token plane then byte planes, 3: fixed width planes from the highest byte
     * @returns {ValueStream} The values
     */
    function fromPlanes(data, pos, end, mode)
    {
        const s = new ByteStream(data, pos, end);
        const count = s.varU();
        const vals = new Array(count).fill(0);
        if (mode === 3)
        {
            const w = s.byte();
            for (let p = w - 1; p >= 0; --p)
            {
                const scale = Math.pow(256, p);
                for (let i = 0; i < count; ++i)
                    vals[i] += s.byte() * scale;
            }
            return new ValueStream(vals);
        }
        const sizes = new Uint8Array(count);
        let maxSize = 0;
        let lim = -1;
        if (mode === 2)
            lim = s.byte();
        for (let i = 0; i < count; ++i)
        {
            const t = s.byte();
            if (mode === 2)
            {
                if (t < lim)
                {
                    vals[i] = t;
                    continue;
                }
                sizes[i] = t - lim + 1;
            }
            else
            {
                sizes[i] = t;
            }
            if (sizes[i] > maxSize)
                maxSize = sizes[i];
        }
        for (let p = 0; p < maxSize; ++p)
        {
            const scale = Math.pow(256, p);
            for (let i = 0; i < count; ++i)
            {
                if (sizes[i] > p)
                    vals[i] += s.byte() * scale;
            }
        }
        if (mode === 2)
        {
            for (let i = 0; i < count; ++i)
            {
                if (sizes[i] > 0)
                    vals[i] += lim;
            }
        }
        for (let i = 0; i < count; ++i)
        {
            if (vals[i] > MaxExact)
                throw new Error("SvgPack: value out of range");
        }
        return new ValueStream(vals);
    }

    /**
     * Write an integer with e decimals (shortest form: no trailing zeros, no zero before the '.')
     * @param {number|bigint} v The integer
     * @param {number} e The decimals (may be negative: trailing zeros)
     * @returns {string} The text
     */
    function formatDecimal(v, e)
    {
        const neg = v < 0;
        let digits = (neg ? -v : v).toString();
        const sign = neg ? "-" : "";
        if (e <= 0)
            return sign + digits + "0".repeat(-e);
        if (digits.length <= e)
            digits = "0".repeat(e + 1 - digits.length) + digits;
        let ip = digits.slice(0, digits.length - e).replace(/^0+/, "");
        const fp = digits.slice(digits.length - e).replace(/0+$/, "");
        if (fp.length === 0)
            return sign + (ip.length === 0 ? "0" : ip);
        return sign + ip + "." + fp;
    }

    /**
     * An exact number of a template (mantissa * 10^-d)
     * @param {number|bigint} m The mantissa
     * @param {number} d The decimals
     * @returns {string} The text
     */
    function formatExact(m, d)
    {
        if ((d >= 0) && (d <= 18))
            return formatDecimal(m, d);
        return m.toString() + "e" + (-d);
    }

    /**
     * The quantization of a path: binary fixed point (value * 2^-E) or decimal steps (value * K * 10^-E)
     */
    class Quant
    {
        /**
         * @param {number} kind 1: decimals, 2: binary, 3: decimal steps
         * @param {ByteStream} hdr The stream with the parameters
         */
        constructor(kind, hdr)
        {
            this.binary = kind === 2;
            this.k = 0;
            if (kind === 2)
            {
                this.e = hdr.varS();
            }
            else
            {
                this.e = hdr.varU();
                if (kind === 3)
                    this.k = hdr.varU();
            }
            /** True if control points may use the coarser grid */
            this.targeted = this.binary || (this.k > 0);
            /** The key of the point history of this quantization */
            this.key = (this.binary ? "b" : "d") + (this.e * 16 + this.k);
            /** The decimals of a binary value */
            this.digits = Math.min(18, this.e);
            this.scale = Math.pow(2, -this.e);
            /** 2^e and 5^e, for the exact integer formatting of binary values with up to 15 decimals (10^15 < 2^53) */
            this.unit = Math.pow(2, this.e);
            this.five = Math.pow(5, this.e);
            this.integerFormat = this.binary && (this.e > 0) && (this.e <= 15);
        }

        /**
         * The text of a quantized value
         * @param {number} v The value
         * @returns {string} The text
         */
        format(v)
        {
            if (!this.binary)
                return formatDecimal(v * Math.max(this.k, 1), this.e);
            if (this.e <= 0)
                return formatDecimal(v * this.scale, 0);
            if (this.integerFormat)
            {
                //  |v| = ip * 2^e + frac, and frac / 2^e = frac * 5^e / 10^e: every digit is exact in integer arithmetic
                const a = v < 0 ? -v : v;
                const ip = Math.floor(a / this.unit);
                let frac = a - ip * this.unit;
                const sign = (v < 0) ? "-" : "";
                if (frac === 0)
                    return (ip === 0) ? "0" : sign + ip;
                frac *= this.five;
                let decimals = this.e;
                while (frac % 10 === 0)
                {
                    frac /= 10;
                    --decimals;
                }
                const digits = frac.toString();
                const fp = (digits.length < decimals) ? "0".repeat(decimals - digits.length) + digits : digits;
                return (ip === 0) ? sign + "." + fp : sign + ip + "." + fp;
            }
            //  v / 2^e is exact as a double, toFixed rounds it exactly (ties away from zero on the absolute value)
            const neg = v < 0;
            let t = (neg ? -v : v) * this.scale;
            t = t.toFixed(this.digits);
            let dot = t.indexOf(".");
            let ip = dot < 0 ? t : t.slice(0, dot);
            let fp = dot < 0 ? "" : t.slice(dot + 1).replace(/0+$/, "");
            if (ip === "0")
                ip = "";
            if (fp.length === 0)
            {
                if (ip.length === 0)
                    return "0";
                return (neg ? "-" : "") + ip;
            }
            return (neg ? "-" : "") + ip + "." + fp;
        }
    }

    /**
     * The end points of all path segments of the files (per quantization), for copies of earlier points
     */
    class PointHistory
    {
        constructor()
        {
            /** @type {number[]} x and y of every point */
            this.points = [];
            /** The number of points */
            this.count = 0;
            /** For every point: the index of the previous point in the same hash bucket, or -1 */
            this.previous = new Int32Array(1024);
            /** The index of the latest point of every hash bucket, or -1 */
            this.heads = new Int32Array(2048).fill(-1);
        }

        /**
         * The hash bucket of a position: equal positions share a bucket, other positions may too (the points are compared)
         * @param {number} x
         * @param {number} y
         * @returns {number} The bucket index
         */
        bucket(x, y)
        {
            const h = Math.imul(x | 0, 0x9E3779B1) ^ Math.imul((y | 0) ^ 0x5bd1e995, 0x85EBCA77);
            return (h ^ (h >>> 15)) & (this.heads.length - 1);
        }

        add(x, y)
        {
            const i = this.count;
            if (i >= this.previous.length)
                this.grow();
            const b = this.bucket(x, y);
            this.previous[i] = this.heads[b];
            this.heads[b] = i;
            this.points.push(x, y);
            this.count = i + 1;
        }

        /** Doubles the capacity and the hash table, and links the points again */
        grow()
        {
            const size = this.previous.length * 2;
            this.previous = new Int32Array(size);
            this.heads = new Int32Array(size * 2).fill(-1);
            const pts = this.points;
            for (let i = 0; i < this.count; ++i)
            {
                const b = this.bucket(pts[i * 2], pts[i * 2 + 1]);
                this.previous[i] = this.heads[b];
                this.heads[b] = i;
            }
        }

        /**
         * The index of an earlier occurrence of a point: most recent first (rank 0), not the last point
         * @returns {number} The point index
         */
        occurrence(x, y, rank)
        {
            const last = this.count - 1;
            const pts = this.points;
            let r = 0;
            for (let i = this.heads[this.bucket(x, y)]; (i >= 0) && (r < 32); i = this.previous[i])
            {
                if ((i === last) || (pts[i * 2] !== x) || (pts[i * 2 + 1] !== y))
                    continue;
                if (r === rank)
                    return i;
                ++r;
            }
            throw new Error("SvgPack: bad point copy");
        }
    }

    /**
     * Round half to even (like .NET Math.Round)
     * @param {number} v The value
     * @returns {number} The rounded value
     */
    function roundEven(v)
    {
        const f = Math.floor(v);
        const d = v - f;
        if (d > 0.5)
            return f + 1;
        if (d < 0.5)
            return f;
        return (f % 2 === 0) ? f : f + 1;
    }

    /**
     * The decoder of an archive (the decompressed blob)
     */
    class Decoder
    {
        /** @param {Uint8Array} blob The decompressed archive */
        constructor(blob)
        {
            const hdr = new ByteStream(blob, 0, blob.length);
            this.readOptions(hdr);
            const n = hdr.varU();
            const order = [];
            for (let i = 0; i < n; ++i)
                order.push(hdr.byte());
            const planar = [];
            for (let i = 0; i < n; ++i)
                planar.push(hdr.byte());
            const lens = new Array(n).fill(0);
            let total = 0;
            for (const i of order)
            {
                lens[i] = hdr.varU();
                total += lens[i];
            }
            let pos = blob.length - total;
            /** @type {(ByteStream|ValueStream)[]} */
            this.st = [];
            for (const i of order)
            {
                this.st[i] = planar[i] !== 0 ? fromPlanes(blob, pos, pos + lens[i], planar[i]) : new ByteStream(blob, pos, pos + lens[i]);
                pos += lens[i];
            }
            //  Streams that a newer encoder doesn't write are empty
            for (let i = 0; i <= S.NumTransform; ++i)
            {
                if (!this.st[i])
                    this.st[i] = new ByteStream(blob, 0, 0);
            }
            this.tags = [];
            this.attrs = [];
            this.unique = [];
            this.colors = [];
            this.prevName = "";
            this.histories = new Map();
            this.numStream = S.Num;
        }

        /**
         * Read the options that the decoder needs
         * @param {ByteStream} s The header
         */
        readOptions(s)
        {
            const v = s.byte();
            if (v !== FormatVersion)
                throw new Error("SvgPack: unknown format version " + v);
            const f = s.varU();
            const F = i => Math.floor(f / Math.pow(2, i)) % 2 === 1;
            this.sharedHistory = F(0);
            this.ctrlRelEnd = F(1);
            this.interleave = F(2);
            this.interleaveCtrl = F(3);
            this.splitCurveEnds = F(4);
            this.interleaveEnds = F(5);
            this.curveEndsWithCtrl = F(6);
            this.smoothPredict = F(7);
            this.frontCoding = F(12);
            this.moveToFront = F(13);
            this.combined = F(15);
            this.tangentFrame = F(16);
            this.splitNums = F(18);
            //  Experimental encodings that this decoder doesn't read: chord prediction, octant lines, joint classes, delta of delta
            if (F(8) || F(9) || F(10) || F(11))
                throw new Error("SvgPack: unsupported encoding options");
            this.ctrlShift = s.varU();
            this.minCopy = s.varU();
            this.minNextCopy = s.varU();
            if (s.varU() !== 0)
                throw new Error("SvgPack: unsupported encoding options");
            s.varU();
            s.varU();
        }

        /**
         * Decode all files
         * @returns {{name: string, svg: string}[]} The files in archive order
         */
        readAll()
        {
            const files = [];
            const fs = this.st[S.Files];
            while (!fs.atEnd)
                files.push(this.readFile());
            return files;
        }

        readFile()
        {
            const fs = this.st[S.Files];
            let name;
            if (this.frontCoding)
            {
                const p = fs.varU();
                name = this.prevName.slice(0, p) + fs.str();
                this.prevName = name;
            }
            else
            {
                name = fs.str();
            }
            const r = fs.varU();
            if (r > 0)
                return { name: name, svg: this.unique[this.unique.length - r] };
            if (!this.sharedHistory)
                this.histories = new Map();
            const out = [];
            this.readNodes(out);
            const svg = out.join("");
            this.unique.push(svg);
            return { name: name, svg: svg };
        }

        readName(names, stream)
        {
            const id = this.st[stream].varU();
            if (id > 0)
                return names[id - 1];
            const n = this.st[S.Names].str();
            names.push(n);
            return n;
        }

        /**
         * Read nodes up to the end marker and write their text
         * @param {string[]} out The text parts
         * @returns {number} The node count
         */
        readNodes(out)
        {
            const ss = this.st[S.Struct];
            let count = 0;
            for (;;)
            {
                const k = ss.byte();
                switch (k)
                {
                    case NodeEnd:
                        return count;
                    case NodeText:
                    case NodeRaw:
                        out.push(this.st[S.Text].str());
                        break;
                    case NodeElement:
                        {
                            const tag = this.readName(this.tags, S.Tags);
                            out.push("<", tag);
                            const c = ss.varU();
                            for (let i = 0; i < c; ++i)
                            {
                                const an = this.readName(this.attrs, S.Attrs);
                                out.push(" ", an, "=\"", this.readValue(an), "\"");
                            }
                            const open = out.length;
                            out.push(">");
                            if (this.readNodes(out) === 0)
                            {
                                out[open] = "/>";
                            }
                            else
                            {
                                out.push("</", tag, ">");
                            }
                        }
                        break;
                    default:
                        throw new Error("SvgPack: bad node kind " + k);
                }
                ++count;
            }
        }

        readValue(name)
        {
            const st = this.st;
            if (name === "d")
            {
                const r = this.decodePath();
                return r !== null ? r : st[S.StrOther].str();
            }
            if (name === "points")
            {
                const r = this.decodePoints();
                return r !== null ? r : st[S.StrOther].str();
            }
            if (NumericAttrs.has(name))
            {
                this.numStream = (this.splitNums && NumStreamOf[name]) || S.Num;
                const r = this.decodeTemplate();
                this.numStream = S.Num;
                return r;
            }
            if (ClassAttrs.has(name))
                return st[S.StrClass].str();
            if (ColorAttrs.has(name))
                return this.readColor();
            return st[S.StrOther].str();
        }

        /** A color: an index in a move to front list (1 based), or 0 and the text */
        readColor()
        {
            const lits = this.st[S.StrColor];
            if (!this.moveToFront)
                return lits.str();
            const i = this.st[S.ColorRef].varU() - 1;
            let v;
            if (i < 0)
                v = lits.str();
            else
                v = this.colors.splice(i, 1)[0];
            this.colors.unshift(v);
            return v;
        }

        /**
         * An exact number: the zig zag mantissa times 16 plus the decimals (15: the decimals follow)
         * @returns {{m: number|bigint, d: number}} The mantissa and the decimals
         */
        readNum()
        {
            const st = this.st;
            const ns = st[this.numStream];
            if (!this.combined)
                return { m: ns.varS(), d: st[S.NumDec].varS() };
            const u = ns.varUBig();
            let z, d;
            if (typeof u === "bigint")
            {
                d = Number(u & 15n);
                z = u >> 4n;
            }
            else
            {
                d = u % 16;
                z = Math.floor(u / 16);
            }
            let m;
            if (typeof z === "bigint")
            {
                m = (z & 1n) ? -((z + 1n) >> 1n) : (z >> 1n);
                if ((m <= BigInt(MaxExact)) && (m >= -BigInt(MaxExact)))
                    m = Number(m);
            }
            else
            {
                m = unzigzag(z);
            }
            if (d === 15)
                d = st[S.NumDec].varS();
            return { m: m, d: d };
        }

        /** Numbers in a text template ("translate(\u0001 \u0001)") */
        decodeTemplate()
        {
            const st = this.st;
            const t = st[S.Template].str();
            if (t === "\u0002")
            {
                //  A single number quantized like path coordinates
                const nd = st[S.NumDec];
                const q = new Quant(nd.varU(), nd);
                return q.format(st[S.Num].varS());
            }
            let s = "";
            let prevNum = false;
            for (const c of t)
            {
                if (c !== "\u0001")
                {
                    s += c;
                    prevNum = false;
                    continue;
                }
                const n = this.readNum();
                if (prevNum && (n.m >= 0))
                    s += " ";
                s += formatExact(n.m, n.d);
                prevNum = true;
            }
            return s;
        }

        history(q)
        {
            let h = this.histories.get(q.key);
            if (!h)
                this.histories.set(q.key, h = new PointHistory());
            return h;
        }

        /** The points of a polygon or polyline */
        decodePoints()
        {
            const st = this.st;
            const hdr = st[S.PathHdr];
            const kind = hdr.varU();
            if (kind === 0)
                return null;
            const q = new Quant(kind, hdr);
            const count = hdr.varU();
            const parts = [];
            let x = 0, y = 0;
            for (let k = 0; k < count; ++k)
            {
                x += st[S.X].varS();
                y += st[S.Y].varS();
                parts.push(q.format(x) + "," + q.format(y));
            }
            return parts.join(" ");
        }

        /** The path data of a d attribute */
        decodePath()
        {
            const st = this.st;
            const hdr = st[S.PathHdr];
            const kind = hdr.varU();
            if (kind === 0)
                return null;
            const q = new Quant(kind, hdr);
            const hist = this.history(q);
            const copyS = st[S.Copy];
            const cmdS = st[S.Cmd];
            const xs = st[S.X];
            const ys = st[this.interleave ? S.X : S.Y];
            const cxs = st[S.CX];
            const cys = st[this.interleaveCtrl ? S.CX : S.CY];
            const cex = this.curveEndsWithCtrl ? cxs : this.splitCurveEnds ? st[S.EX] : xs;
            const cey = this.curveEndsWithCtrl ? cys : this.splitCurveEnds ? st[this.interleaveEnds ? S.EX : S.EY] : ys;
            const os = st[S.Other];
            const fs = st[S.Flags];
            const cs = q.targeted ? this.ctrlShift : 0;
            const cm = Math.pow(2, cs);
            const tmp = [0, 0, 0, 0, 0, 0];
            let pc2x = 0, pc2y = 0, pValid = false;
            let cx = 0, cy = 0, sx = 0, sy = 0;
            let prev = "";
            let s = "";
            let first = true;
            /** Append a value, separated by a space unless it starts with '-' or comes first */
            const num = v =>
            {
                if ((!first) && (v >= 0))
                    s += " ";
                first = false;
                s += q.format(v);
            };
            for (;;)
            {
                const cb = cmdS.byte();
                if (cb === 0)
                    break;
                if ((cb >= CopyForward) && (cb <= CopyNextReverse))
                {
                    let j, len, step;
                    if (cb <= CopyReverse)
                    {
                        j = hist.count - copyS.varU();
                        len = copyS.varU() + this.minCopy;
                        step = cb === CopyForward ? 1 : -1;
                    }
                    else
                    {
                        const rank = copyS.varU();
                        len = copyS.varU() + this.minNextCopy;
                        step = cb === CopyNextForward ? 1 : -1;
                        j = hist.occurrence(cx, cy, rank) + step;
                    }
                    const jEnd = j + (len - 1) * step;
                    if ((j < 0) || (j >= hist.count) || (jEnd < 0) || (jEnd >= hist.count))
                        throw new Error("SvgPack: bad point copy");
                    //  Every copy may double the history: a limit for damaged data
                    if (hist.count + len > MaxPoints)
                        throw new Error("SvgPack: too many path points");
                    s += prev !== "L" ? "L" : " ";
                    prev = "L";
                    const pts = hist.points;
                    for (let k = 0; k < len; ++k)
                    {
                        const pi = (j + k * step) * 2;
                        const px = pts[pi], py = pts[pi + 1];
                        if ((k > 0) && (px >= 0))
                            s += " ";
                        s += q.format(px);
                        if (py >= 0)
                            s += " ";
                        s += q.format(py);
                        hist.add(px, py);
                        cx = px;
                        cy = py;
                    }
                    pValid = false;
                    continue;
                }
                const c = String.fromCharCode(cb);
                const lc = c.toLowerCase();
                const rel = c === lc;
                if ((c !== prev) || (lc === "m"))
                    s += c;
                else
                    s += " ";
                prev = c;
                const bx = rel ? cx : 0;
                const by = rel ? cy : 0;
                const curve = "csqta".indexOf(lc) >= 0;
                const ex = curve ? cex : xs;
                const ey = curve ? cey : ys;
                let cubic = false;
                first = true;
                switch (lc)
                {
                    case "z":
                        cx = sx;
                        cy = sy;
                        break;
                    case "h":
                        cx += xs.varS();
                        num(cx - bx);
                        break;
                    case "v":
                        cy += ys.varS();
                        num(cy - by);
                        break;
                    case "a":
                        {
                            const f = fs.byte();
                            const rx = os.varS();
                            num(rx);
                            num((f & 8) !== 0 ? rx : os.varS());
                            let rm = 0, rd = 0;
                            if ((f & 4) === 0)
                            {
                                const n = this.readNum();
                                rm = n.m;
                                rd = n.d;
                            }
                            s += " " + formatExact(rm, rd);
                            s += " " + (f & 1) + " " + ((f >> 1) & 1);
                            cx += ex.varS();
                            cy += ey.varS();
                            s += " ";
                            first = true;
                            num(cx - bx);
                            num(cy - by);
                        }
                        break;
                    default:
                        {
                            const n = ArgCount[lc];
                            if (n === undefined)
                                throw new Error("SvgPack: bad path command " + cb);
                            const qcx = cx, qcy = cy;
                            const endRel = this.ctrlRelEnd && ((lc === "c") || (lc === "s")) ? n - 4 : -1;
                            for (let k = 0; k < n - 2; k += 2)
                            {
                                if (k === endRel)
                                    continue;
                                let rx = qcx, ry = qcy;
                                const smooth = (k === 0) && this.smoothPredict && pValid && (lc === "c");
                                if (smooth)
                                {
                                    rx = 2 * qcx - pc2x;
                                    ry = 2 * qcy - pc2y;
                                }
                                if (smooth && this.tangentFrame && ((qcx !== pc2x) || (qcy !== pc2y)))
                                {
                                    //  Along and across the incoming tangent
                                    const ta = cxs.varS(), tb = cys.varS();
                                    const tx = qcx - pc2x, ty = qcy - pc2y;
                                    const sc = cm / Math.sqrt(tx * tx + ty * ty);
                                    tmp[k] = rx + roundEven((ta * tx - tb * ty) * sc);
                                    tmp[k + 1] = ry + roundEven((ta * ty + tb * tx) * sc);
                                    continue;
                                }
                                tmp[k] = rx + cxs.varS() * cm;
                                tmp[k + 1] = ry + cys.varS() * cm;
                            }
                            cx += ex.varS();
                            cy += ey.varS();
                            if (endRel >= 0)
                            {
                                tmp[endRel] = cx + cxs.varS() * cm;
                                tmp[endRel + 1] = cy + cys.varS() * cm;
                            }
                            for (let k = 0; k < n - 2; k += 2)
                            {
                                num(tmp[k] - bx);
                                num(tmp[k + 1] - by);
                            }
                            if ((lc === "c") || (lc === "s"))
                            {
                                pc2x = tmp[n - 4];
                                pc2y = tmp[n - 3];
                                cubic = true;
                            }
                            num(cx - bx);
                            num(cy - by);
                            if (lc === "m")
                            {
                                sx = cx;
                                sy = cy;
                            }
                        }
                        break;
                }
                if (lc !== "z")
                    hist.add(cx, cy);
                pValid = cubic;
            }
            return s;
        }
    }

    /**
     * Brotli decompression with DecompressionStream, for runtimes that support "brotli" there (Chrome doesn't: serve the archive with "Content-Encoding: br" instead)
     * @param {Uint8Array} data The compressed bytes
     * @returns {Promise<Uint8Array>} The decompressed bytes
     */
    async function decompress(data)
    {
        const ds = new DecompressionStream("brotli");
        const r = new Response(new Blob([data]).stream().pipeThrough(ds));
        return new Uint8Array(await r.arrayBuffer());
    }

    /**
     * The decoded files of an archive
     */
    class Archive
    {
        /** @param {{name: string, svg: string}[]} files The files */
        constructor(files)
        {
            /** @type {{name: string, svg: string}[]} The files in archive order */
            this.files = files;
            /** @type {Map<string, string>} */
            this.byName = new Map(files.map(f => [f.name, f.svg]));
            /** @type {Map<string, string>} Object urls made so far */
            this.urls = new Map();
        }

        /** @returns {string[]} The file names */
        get names() { return this.files.map(f => f.name); }

        /**
         * The svg text of a file (for inlining)
         * @param {string} name The file name
         * @returns {string} The svg text
         */
        text(name)
        {
            const t = this.byName.get(name);
            if (t === undefined)
                throw new Error("SvgPack: no file " + name);
            return t;
        }

        /**
         * An image/svg+xml blob of a file
         * @param {string} name The file name
         * @returns {Blob} The blob
         */
        blob(name)
        {
            return new Blob([this.text(name)], { type: "image/svg+xml" });
        }

        /**
         * An object url of a file (for img src), made once per file, see revoke
         * @param {string} name The file name
         * @returns {string} The url
         */
        url(name)
        {
            let u = this.urls.get(name);
            if (!u)
                this.urls.set(name, u = URL.createObjectURL(this.blob(name)));
            return u;
        }

        /**
         * A loaded image of a file (for canvas drawImage)
         * @param {string} name The file name
         * @returns {Promise<HTMLImageElement>} The image
         */
        image(name)
        {
            return new Promise((resolve, reject) =>
            {
                const img = new Image();
                img.onload = () => resolve(img);
                img.onerror = () => reject(new Error("SvgPack: can't load " + name));
                img.src = this.url(name);
            });
        }

        /** Release the object urls */
        revoke()
        {
            for (const u of this.urls.values())
                URL.revokeObjectURL(u);
            this.urls.clear();
        }
    }

    const SvgPack = {
        /**
         * Decode a decompressed archive
         * @param {Uint8Array|ArrayBuffer} data The decompressed bytes
         * @returns {Archive} The files
         */
        decode(data)
        {
            const bytes = data instanceof Uint8Array ? data : new Uint8Array(data);
            return new Archive(new Decoder(bytes).readAll());
        },

        decompress: decompress,

        /**
         * Fetch and decode an archive.
         * The archive file is one Brotli stream: serve it with "Content-Encoding: br" and the browser decompresses it.
         * @param {string} url The url of the archive
         * @param {boolean} [compressed] True if the response body is still Brotli compressed, to decompress it here (needs DecompressionStream with "brotli")
         * @returns {Promise<Archive>} The files
         */
        async load(url, compressed = false)
        {
            const r = await fetch(url);
            if (!r.ok)
                throw new Error("SvgPack: " + url + ": " + r.status);
            let bytes = new Uint8Array(await r.arrayBuffer());
            if (compressed)
                bytes = await decompress(bytes);
            return SvgPack.decode(bytes);
        },

        Archive: Archive,
    };

    if ((typeof module !== "undefined") && module.exports)
        module.exports = SvgPack;
    else
        root.SvgPack = SvgPack;
})(typeof globalThis !== "undefined" ? globalThis : this);
