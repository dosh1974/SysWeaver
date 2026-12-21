using Svg;
using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Xml.Linq;

namespace SysWeaver.Minifier
{
    public static partial class SvgMinifier
    {


        /// <summary>
        /// The rendering based attribute removal of the Rules step (clip-rule / fill-rule, <see cref="SvgMinifierParams.TryRemoveAttributes"/>).
        /// An attribute is removed if the document renders identically without it (compared with the reference image, rendered before the first test).
        /// Every render records the fills (path object, owner element and graphics state) through a <see cref="RecordingRenderer"/>, so that most
        /// removals can be proven without rendering the document again (see <see cref="TryProve"/>), and the other fill-rule removals only need to render
        /// the pixels that the element's fills can change. The decisions are the same as rendering the whole document for every test.
        /// </summary>
        sealed class RuleRemover : IDisposable
        {
            /// <param name="doc">The document</param>
            /// <param name="tryRemoveAll">True if any attribute is tested (<see cref="SvgMinifierParams.TryRemoveAttributes"/>), not only clip-rule and fill-rule</param>
            public RuleRemover(XDocument doc, bool tryRemoveAll)
            {
                Doc = doc;
                TryRemoveAll = tryRemoveAll;
            }

            readonly XDocument Doc;
            readonly bool TryRemoveAll;

            /// <summary>
            /// The reference image (null until rendered, or if rendering failed).
            /// If the fill-rule removals can be proven, the reference isn't rendered: the document is rendered once with a one pixel clip to record the fills
            /// (and verify that it can be rendered), the reference pixels of the region a test needs are rendered from the current document (that renders like the reference).
            /// </summary>
            Bitmap Ref;

            /// <summary>
            /// A bitmap of the reference size with the reference pixels of the last tested region (if <see cref="Ref"/> is null)
            /// </summary>
            Bitmap RefPart;

            /// <summary>
            /// True if the reference image couldn't be rendered (nothing can be verified)
            /// </summary>
            public bool Failed;

            /// <summary>
            /// A bitmap of the reference size to render the tests into (reused)
            /// </summary>
            Bitmap Scratch;

            /// <summary>
            /// The render that matches the current document (the reference or the last accepted test render, the current document renders identically),
            /// null if the reference wasn't rendered by <see cref="RenderRecorded"/>
            /// </summary>
            RenderRecord Current;

            /// <summary>
            /// 0 = not checked, 1 = fill-rule removals can be proven, -1 = they can't (the document uses features that render off screen)
            /// </summary>
            int FillProofs;

            /// <summary>
            /// 0 = not checked, 1 = the document has no clipPath element (clip-rule is never used), -1 = it has
            /// </summary>
            int ClipProofs;

            /// <summary>
            /// The bitmap the proofs render into (transparent outside of a running proof)
            /// </summary>
            Bitmap CovBitmap;
            Graphics CovGraphics;

            /// <summary>
            /// Set if an attribute was removed after rendering the document (not proven), cleared by the caller
            /// </summary>
            public bool RenderedRemoval;

            public void Dispose()
            {
                BitmapPool.Return(Ref, false);
                Ref = null;
                BitmapPool.Return(RefPart, false);
                RefPart = null;
                BitmapPool.Return(Scratch, false);
                Scratch = null;
                Current?.Dispose();
                Current = null;
                CovGraphics?.Dispose();
                CovGraphics = null;
                //  Every proof clears what it drew
                BitmapPool.Return(CovBitmap, true);
                CovBitmap = null;
            }

            /// <summary>
            /// The clip of the render that only records the fills
            /// </summary>
            static readonly Rectangle OnePixel = new Rectangle(0, 0, 1, 1);

            /// <summary>
            /// Render the document (when the first attribute is tested): only record the fills if the fill-rule removals can be proven
            /// and the fills can be rendered (see <see cref="RenderRecord.Safe"/>), else render the reference image
            /// </summary>
            /// <returns>False if the document can't be rendered</returns>
            bool EnsureRendered()
            {
                if ((Current != null) || (Ref != null))
                    return true;
                if (Failed)
                    return false;
                if (!TryRemoveAll)
                {
                    if (FillProofs == 0)
                        FillProofs = CanProveFills(Doc) ? 1 : -1;
                    if (FillProofs > 0)
                    {
                        var r = RenderRecorded(Doc, null, OnePixel);
                        if ((r != null) && r.Safe)
                        {
                            Scratch = r.Bitmap;
                            r.Bitmap = null;
                            Current = r;
                            return true;
                        }
                        r?.Dispose();
                    }
                }
                return EnsureRef();
            }

            /// <summary>
            /// Render the reference image if not done already (the current document renders like the reference)
            /// </summary>
            /// <returns>False if the document can't be rendered</returns>
            bool EnsureRef()
            {
                if (Ref != null)
                    return true;
                if (Failed)
                    return false;
                var r = RenderRecorded(Doc, null);
                if (r == null)
                {
                    //  Same as the validation renderer (the recording renderer must not change what can be rendered)
                    Ref = GetValidationRef(Doc);
                    Failed = Ref == null;
                    return !Failed;
                }
                Ref = r.Bitmap;
                r.Bitmap = null;
                Current?.Dispose();
                Current = r;
                return true;
            }

            /// <summary>
            /// Get the reference pixels of a region (if it isn't empty and the reference isn't rendered), else the reference
            /// </summary>
            /// <returns>The bitmap with the reference pixels, null if the document can't be rendered</returns>
            Bitmap GetRef(Rectangle region)
            {
                if (Ref != null)
                    return Ref;
                if (!region.IsEmpty)
                {
                    //  The current document is already parsed
                    var cur = Current;
                    var r = cur?.Svg != null ? Redraw(cur, RefPart, region) : RenderRecorded(Doc, RefPart, region);
                    RefPart = null;
                    if (r != null)
                    {
                        RefPart = r.Bitmap;
                        r.Bitmap = null;
                        var safe = r.Safe;
                        r.Dispose();
                        if (safe)
                            return RefPart;
                    }
                }
                return EnsureRef() ? Ref : null;
            }

            /// <summary>
            /// Try to remove an attribute of a shape element: removed if the document renders identically without it.
            /// If it can't be removed it's added again (as the last attribute).
            /// </summary>
            /// <returns>True if the attribute was removed</returns>
            public bool TryRemove(XElement element, String name)
            {
                if (Failed)
                    return false;
                var attr = element.Attribute(name);
                if (attr == null)
                    return false;
                if (!EnsureRendered())
                    return false;
                var pr = TryProve(element, name, out var region);
                if (pr)
                {
                    attr.Remove();
                    return true;
                }
                var xname = attr.Name;
                var prev = attr.Value;
                //  Only the region where the removal can change pixels is rendered and compared (everything if unknown)
                var refImage = GetRef(region);
                if (refImage == null)
                    return false;
                //  A fill-rule of an element whose fills are recorded is removed from the parsed document too, and the document is drawn again
                //  (the paths are kept, the fill-rule is read with inheritance when a path is filled).
                //  Not if the element has a style attribute, that can set the fill-rule.
                var cur = Current;
                SvgElement se = null;
                Object seValue = null;
                if ((FillProofs > 0) && (name == "fill-rule") && (cur?.Svg != null) && (cur.OwnerList != null) && (element.Attribute("style") == null))
                {
                    foreach (var o in cur.OwnerList)
                    {
                        if (o.X == element)
                        {
                            se = o.S;
                            break;
                        }
                    }
                    if ((se != null) && (!GetSvgAttributes(se).TryGetValue(name, out seValue)))
                        se = null;
                }
                attr.Remove();
                RenderRecord test = null;
                if (se != null)
                {
                    GetSvgAttributes(se).Remove(name);
                    var reuse = Scratch;
                    Scratch = null;
                    test = Redraw(cur, reuse, region, true);
                    if ((test == null) || (!test.Safe))
                    {
                        GetSvgAttributes(se)[name] = seValue;
                        se = null;
                        if (test != null)
                        {
                            Scratch = test.Bitmap;
                            test.Bitmap = null;
                            test.Dispose();
                            test = null;
                        }
                    }
                }
                test ??= RenderRecorded(Doc, Scratch, region);
                Scratch = null;
                if ((test != null) && (!test.Safe) && (Ref == null))
                {
                    //  The removal made the document unsafe to render in parts (not expected for clip-rule and fill-rule): decide with the whole reference
                    Scratch = test.Bitmap;
                    test.Bitmap = null;
                    test.Dispose();
                    element.SetAttributeValue(xname, prev);
                    if (!EnsureRef())
                        return false;
                    region = Rectangle.Empty;
                    refImage = Ref;
                    attr = element.Attribute(xname);
                    attr.Remove();
                    test = RenderRecorded(Doc, Scratch, region);
                    Scratch = null;
                }
                if (test != null)
                {
                    var bm = test.Bitmap;
                    test.Bitmap = null;
                    Scratch = bm;
                    if (region.IsEmpty ? AreEqual(refImage, bm) : AreEqual(refImage, bm, region))
                    {
                        //  The current document renders like this test now
                        Current?.Dispose();
                        Current = test;
                        RenderedRemoval = true;
                        return true;
                    }
                    test.Dispose();
                }
                if (se != null)
                    GetSvgAttributes(se)[name] = seValue;
                element.SetAttributeValue(xname, prev);
                return false;
            }

            /// <summary>
            /// True if removing the attribute provably doesn't change the rendering of the current document (that renders like the reference image).
            /// clip-rule: only read by clip paths, a document without a clipPath element never uses it.
            /// fill-rule: only read when the element's own path is filled (the element has no child elements that could inherit it, and the document
            /// has no markers, filters, masks, patterns, opacity or style elements that could render it off screen, where the fills aren't recorded).
            /// If the coverage of every recorded fill of the element is the same with the nonzero and the evenodd rule, the rendering can't change.
            /// </summary>
            /// <param name="element">The element</param>
            /// <param name="name">The attribute name</param>
            /// <param name="region">If the removal isn't proven: the region outside of which the removal can't change any pixel (if known, else empty)</param>
            bool TryProve(XElement element, String name, out Rectangle region)
            {
                region = Rectangle.Empty;
                var cur = Current;
                if (cur == null)
                    return false;
                if (name == "clip-rule")
                {
                    if (ClipProofs == 0)
                        ClipProofs = HasElement(Doc, "clipPath") ? -1 : 1;
                    return ClipProofs > 0;
                }
                if (name != "fill-rule")
                    return false;
                if (FillProofs == 0)
                    FillProofs = CanProveFills(Doc) ? 1 : -1;
                if (FillProofs < 0)
                    return false;
                if (element.HasElements)
                    return false;
                var owners = cur.Owners;
                if ((owners == null) || (!owners.Contains(element)))
                {
                    //  Not an element whose fills were recorded
                    return false;
                }
                //  True while all coverages could be compared, the pixels where they differ
                bool compared = true;
                var diff = Rectangle.Empty;
                var w = cur.Width;
                var h = cur.Height;
                var bounds = Rectangle.Empty;
                foreach (var f in cur.Fills)
                {
                    if (f.Owner != element)
                        continue;
                    if (!TryGetBounds(f, w, h, out var r, out var raw))
                    {
                        //  Unknown bounds: no proof, no region
                        return false;
                    }
                    if (r.IsEmpty)
                        continue;
                    bounds = bounds.IsEmpty ? r : Rectangle.Union(bounds, r);
                    if (!compared)
                        continue;
                    if (!TryCompareCoverage(f, raw, w, h, out var d))
                        compared = false;
                    else if (!d.IsEmpty)
                        diff = diff.IsEmpty ? d : Rectangle.Union(diff, d);
                }
                if (!compared)
                {
                    region = bounds;
                    return false;
                }
                //  The removal can only change the pixels where the coverage differs (no fills: the fill-rule wasn't used)
                diff.Intersect(new Rectangle(0, 0, w, h));
                if (diff.IsEmpty)
                    return true;
                region = diff;
                return false;
            }

            /// <summary>
            /// Get the pixels that a fill can change (the device bounds of the path plus a margin for anti aliasing)
            /// </summary>
            /// <param name="f">The fill</param>
            /// <param name="w">The image width</param>
            /// <param name="h">The image height</param>
            /// <param name="rect">The pixels in the image (may be empty)</param>
            /// <param name="raw">The pixels, not clamped to the image (but to the positive coordinates)</param>
            /// <returns>False if the bounds can't be computed</returns>
            static bool TryGetBounds(FillRecord f, int w, int h, out Rectangle rect, out Rectangle raw)
            {
                rect = Rectangle.Empty;
                raw = Rectangle.Empty;
                if (!f.HaveBounds)
                    return false;
                var b = f.Bounds;
                //  Anti aliasing and the pixel offset can touch a pixel outside of the bounds
                const int margin = 3;
                const double max = 1 << 24;
                var x0 = Math.Max(0, Math.Floor(b.X) - margin);
                var y0 = Math.Max(0, Math.Floor(b.Y) - margin);
                var x1 = Math.Min(max, Math.Ceiling(b.Right) + margin);
                var y1 = Math.Min(max, Math.Ceiling(b.Bottom) + margin);
                if ((x1 > x0) && (y1 > y0))
                    raw = new Rectangle((int)x0, (int)y0, (int)(x1 - x0), (int)(y1 - y0));
                x1 = Math.Min(w, x1);
                y1 = Math.Min(h, y1);
                if ((x1 > x0) && (y1 > y0))
                    rect = new Rectangle((int)x0, (int)y0, (int)(x1 - x0), (int)(y1 - y0));
                return true;
            }

            /// <summary>
            /// Render the path of a fill with the nonzero and the evenodd rule (same transform and graphics state) and compare the coverage
            /// </summary>
            /// <param name="f">The fill</param>
            /// <param name="rect">The pixels the fill can change, not clamped to the image (see <see cref="TryGetBounds"/>), intersects the image</param>
            /// <param name="w">The image width</param>
            /// <param name="h">The image height</param>
            /// <param name="diff">The bounds of the pixels where the coverage differs (empty if none, may be outside of the image)</param>
            /// <returns>False if the coverage couldn't be rendered</returns>
            bool TryCompareCoverage(FillRecord f, Rectangle rect, int w, int h, out Rectangle diff)
            {
                diff = Rectangle.Empty;
                var cb = CovBitmap;
                //  Any bitmap that contains the image (the coordinates are the same), the pixels outside of the image are compared too
                if ((cb == null) || (cb.Width < w) || (cb.Height < h))
                {
                    CovGraphics?.Dispose();
                    CovGraphics = null;
                    BitmapPool.Return(cb, true);
                    cb = CovBitmap = BitmapPool.Rent(w, h, true, true);
                    CovGraphics = Graphics.FromImage(cb);
                }
                //  Everything that is drawn must be cleared
                rect.Intersect(new Rectangle(0, 0, cb.Width, cb.Height));
                var g = CovGraphics;
                g.PageUnit = f.PageUnit;
                g.PageScale = f.PageScale;
                g.SmoothingMode = f.SmoothingMode;
                g.PixelOffsetMode = f.PixelOffsetMode;
                g.CompositingMode = CompositingMode.SourceOver;
                g.Transform = f.Transform;
                var size = rect.Width * rect.Height * 4;
                var buffer = ArrayPool<byte>.Shared.Rent(size);
                var gp = f.Path;
                var org = gp.FillMode;
                try
                {
                    gp.FillMode = FillMode.Winding;
                    g.FillPath(Brushes.Black, gp);
                    g.Flush(FlushIntention.Sync);
                    ReadAndClear(cb, rect, buffer, false);
                    gp.FillMode = FillMode.Alternate;
                    g.FillPath(Brushes.Black, gp);
                    g.Flush(FlushIntention.Sync);
                    diff = ReadAndClear(cb, rect, buffer, true);
                    return true;
                }
                catch
                {
                    //  The bitmap may be dirty
                    CovGraphics?.Dispose();
                    CovGraphics = null;
                    CovBitmap?.Dispose();
                    CovBitmap = null;
                    return false;
                }
                finally
                {
                    gp.FillMode = org;
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }

            /// <summary>
            /// Copy (or compare) the pixels of the rectangle (which contains everything drawn since the last clear) and clear them to transparent
            /// </summary>
            /// <param name="bm">The bitmap</param>
            /// <param name="rect">The rectangle</param>
            /// <param name="buffer">The pixels (rows of rect.Width * 4 bytes)</param>
            /// <param name="compare">False to copy the pixels to the buffer, true to compare them with the buffer</param>
            /// <returns>The bounds of the pixels that differ from the buffer (empty if none or not compared)</returns>
            static unsafe Rectangle ReadAndClear(Bitmap bm, Rectangle rect, byte[] buffer, bool compare)
            {
                var d = bm.LockBits(rect, ImageLockMode.ReadWrite, CleanFormat);
                try
                {
                    var rw = rect.Width;
                    var p = (byte*)d.Scan0;
                    var stride = d.Stride;
                    var h = rect.Height;
                    var pixels = MemoryMarshal.Cast<byte, uint>(buffer.AsSpan());
                    int x0 = int.MaxValue, x1 = -1, y0 = -1, y1 = -1;
                    for (int y = 0; y < h; ++y)
                    {
                        var row = new Span<uint>(p + (long)y * stride, rw);
                        var b = pixels.Slice(y * rw, rw);
                        if (!compare)
                        {
                            row.CopyTo(b);
                        }
                        else
                        {
                            var first = row.CommonPrefixLength(b);
                            if (first < rw)
                            {
                                var last = rw - 1;
                                while (row[last] == b[last])
                                    --last;
                                x0 = Math.Min(x0, first);
                                x1 = Math.Max(x1, last);
                                if (y0 < 0)
                                    y0 = y;
                                y1 = y;
                            }
                        }
                        row.Clear();
                    }
                    if (y0 < 0)
                        return Rectangle.Empty;
                    return new Rectangle(rect.X + x0, rect.Y + y0, x1 - x0 + 1, y1 - y0 + 1);
                }
                finally
                {
                    bm.UnlockBits(d);
                }
            }

            /// <summary>
            /// Element names of features that render elements off screen (with another renderer, the fills aren't recorded),
            /// a fill-rule removal can't be proven in a document that has any of these
            /// </summary>
            static readonly HashSet<String> NoFillProofElements = new(StringComparer.OrdinalIgnoreCase)
            {
                "filter", "mask", "pattern", "marker", "image", "foreignObject", "switch",
            };

            /// <summary>
            /// True if the css text has an "opacity" property (not fill-opacity or stroke-opacity)
            /// </summary>
            static bool HasCssOpacity(String css)
            {
                var i = 0;
                for (; ; )
                {
                    i = css.IndexOf("opacity", i, StringComparison.OrdinalIgnoreCase);
                    if (i < 0)
                        return false;
                    if ((i == 0) || (css[i - 1] != '-'))
                        return true;
                    i += 7;
                }
            }

            /// <summary>
            /// True if no element of the document renders off screen (see <see cref="NoFillProofElements"/>), and no opacity is less than one.
            /// Style elements are allowed if their css has no opacity, fill-rule or import (css can only render off screen with an opacity,
            /// filters, masks and markers need elements, and a css fill-rule would be removed with the attribute from a parsed element).
            /// </summary>
            static bool CanProveFills(XDocument doc)
            {
                foreach (var el in doc.Descendants())
                {
                    var ln = el.Name.LocalName;
                    if (NoFillProofElements.Contains(ln))
                        return false;
                    if (ln.Equals("style", StringComparison.OrdinalIgnoreCase))
                    {
                        var css = el.Value;
                        if (HasCssOpacity(css) || css.Contains("fill-rule", StringComparison.OrdinalIgnoreCase) || css.Contains("@import", StringComparison.OrdinalIgnoreCase))
                            return false;
                    }
                    foreach (var a in el.Attributes())
                    {
                        var an = a.Name.LocalName;
                        if (an.Equals("opacity", StringComparison.OrdinalIgnoreCase))
                        {
                            if (!a.Value.AsSpan().Trim().SequenceEqual("1"))
                                return false;
                            continue;
                        }
                        if (an.Equals("style", StringComparison.OrdinalIgnoreCase) && HasCssOpacity(a.Value))
                            return false;
                    }
                }
                return true;
            }

            static bool HasElement(XDocument doc, String localName)
            {
                foreach (var el in doc.Descendants())
                {
                    if (el.Name.LocalName.Equals(localName, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                return false;
            }
        }

        /// <summary>
        /// Map the xml elements with a fill-rule attribute to their parsed svg elements (walking both trees in parallel).
        /// Returns false if the trees don't match.
        /// </summary>
        static bool MapFillRuleElements(XElement x, SvgElement s, List<FillOwner> owners)
        {
            if (!String.Equals(GetElementName(s), x.Name.LocalName, StringComparison.Ordinal))
                return false;
            if ((x.Attribute("fill-rule") != null) && (s is SvgVisualElement))
            {
                var getter = GetPathGetter(s.GetType());
                if (getter != null)
                    owners.Add(new FillOwner(x, s, getter));
            }
            var children = s.Children;
            var cc = children.Count;
            int i = 0;
            foreach (var xc in x.Elements())
            {
                if (i >= cc)
                    return false;
                if (!MapFillRuleElements(xc, children[i], owners))
                    return false;
                ++i;
            }
            return i == cc;
        }

        /// <summary>
        /// Getters of the cached path field ("_path") of the svg element types, null if a type has none
        /// </summary>
        static readonly ConcurrentDictionary<Type, Func<SvgElement, GraphicsPath>> PathGetters = new();

        static Func<SvgElement, GraphicsPath> GetPathGetter(Type t) => PathGetters.GetOrAdd(t, static type =>
        {
            for (var x = type; (x != null) && (x != typeof(SvgElement)); x = x.BaseType)
            {
                var f = x.GetField("_path", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                if ((f == null) || (f.FieldType != typeof(GraphicsPath)))
                    continue;
                var p = Expression.Parameter(typeof(SvgElement));
                return Expression.Lambda<Func<SvgElement, GraphicsPath>>(Expression.Field(Expression.Convert(p, x), f), p).Compile();
            }
            return null;
        });

        /// <summary>
        /// An element whose fills are recorded (the fills of its own cached path)
        /// </summary>
        /// <summary>
        /// Get the attributes of an svg element (a protected property)
        /// </summary>
        static readonly Func<SvgElement, SvgAttributeCollection> GetSvgAttributes = CreateAttributesGetter();

        static Func<SvgElement, SvgAttributeCollection> CreateAttributesGetter()
        {
            var p = Expression.Parameter(typeof(SvgElement), "e");
            var prop = typeof(SvgElement).GetProperty("Attributes", BindingFlags.Instance | BindingFlags.NonPublic);
            return Expression.Lambda<Func<SvgElement, SvgAttributeCollection>>(Expression.Property(p, prop), p).Compile();
        }

        sealed class FillOwner
        {
            public FillOwner(XElement x, SvgElement s, Func<SvgElement, GraphicsPath> getPath)
            {
                X = x;
                S = s;
                GetPath = getPath;
            }

            public readonly XElement X;
            public readonly SvgElement S;
            public readonly Func<SvgElement, GraphicsPath> GetPath;
        }

        /// <summary>
        /// A fill of a render: the path object, the element that owned the path when it was filled (null if none of the recorded elements) and the graphics state
        /// </summary>
        sealed class FillRecord : IDisposable
        {
            public FillRecord(GraphicsPath path, XElement owner, Graphics g)
            {
                Path = path;
                Owner = owner;
                var t = g.Transform;
                Transform = t;
                SmoothingMode = g.SmoothingMode;
                PixelOffsetMode = g.PixelOffsetMode;
                PageUnit = g.PageUnit;
                PageScale = g.PageScale;
                HaveBounds = TryGetDeviceBounds(path, t, out Bounds);
            }

            public readonly GraphicsPath Path;
            /// <summary>
            /// The bounds of the path with the transform (valid if <see cref="HaveBounds"/> is true)
            /// </summary>
            public readonly RectangleF Bounds;
            /// <summary>
            /// False if the bounds can't be computed or aren't finite
            /// </summary>
            public readonly bool HaveBounds;
            public readonly XElement Owner;
            public readonly Matrix Transform;
            public readonly SmoothingMode SmoothingMode;
            public readonly PixelOffsetMode PixelOffsetMode;
            public readonly GraphicsUnit PageUnit;
            public readonly float PageScale;

            public void Dispose() => Transform.Dispose();
        }

        /// <summary>
        /// Get the bounds of a path with a transform
        /// </summary>
        /// <returns>False if the bounds can't be computed or aren't finite</returns>
        static bool TryGetDeviceBounds(GraphicsPath path, Matrix transform, out RectangleF bounds)
        {
            try
            {
                bounds = path.GetBounds(transform);
            }
            catch
            {
                bounds = RectangleF.Empty;
                return false;
            }
            return float.IsFinite(bounds.X) && float.IsFinite(bounds.Y) && float.IsFinite(bounds.Width) && float.IsFinite(bounds.Height);
        }

        /// <summary>
        /// The largest device coordinate of a path that is considered safe to render (see <see cref="RenderRecord.Safe"/>)
        /// </summary>
        const float SafeCoordinate = 1 << 22;

        static bool IsSafe(RectangleF b, float margin) =>
            (b.Left >= (margin - SafeCoordinate)) && (b.Top >= (margin - SafeCoordinate)) && (b.Right <= (SafeCoordinate - margin)) && (b.Bottom <= (SafeCoordinate - margin));

        /// <summary>
        /// A recorded render: the image, the parsed document and its fills
        /// </summary>
        sealed class RenderRecord : IDisposable
        {
            public Bitmap Bitmap;
            public SvgDocument Svg;
            public List<FillRecord> Fills;
            /// <summary>
            /// The elements with a fill-rule attribute whose fills were recorded (null if the xml and svg trees didn't match)
            /// </summary>
            public HashSet<XElement> Owners;
            /// <summary>
            /// The elements whose fills are attributed (null if the xml and svg trees didn't match)
            /// </summary>
            public List<FillOwner> OwnerList;
            public int Width, Height;
            /// <summary>
            /// True if everything that was drawn are fills and solid strokes of paths with finite device coordinates within +/- <see cref="SafeCoordinate"/>
            /// (no images, dashes or very wide pens), so a render clipped to a region throws if and only if a render of everything throws
            /// </summary>
            public bool Safe;

            public void Dispose()
            {
                BitmapPool.Return(Bitmap, false);
                Bitmap = null;
                var f = Fills;
                if (f != null)
                {
                    foreach (var x in f)
                        x.Dispose();
                    Fills = null;
                }
            }
        }

        /// <summary>
        /// Render a recorded document again (it may have been changed)
        /// </summary>
        /// <param name="rec">The recorded render</param>
        /// <param name="reuse">A bitmap to render into if it has the right size (disposed otherwise), may be null</param>
        /// <param name="clip">If not empty only these pixels are rendered (the others are undefined)</param>
        /// <param name="record">True to record the fills (the render gets the document and its owners), false for an image only</param>
        /// <returns>The render, null if the document can't be rendered</returns>
        static RenderRecord Redraw(RenderRecord rec, Bitmap reuse, Rectangle clip, bool record = false)
        {
            var w = rec.Width;
            var h = rec.Height;
            Bitmap bm = null;
            List<FillRecord> fills = record ? new List<FillRecord>() : null;
            try
            {
                if ((reuse != null) && (reuse.Width == w) && (reuse.Height == h))
                {
                    bm = reuse;
                }
                else
                {
                    BitmapPool.Return(reuse, false);
                    bm = BitmapPool.Rent(w, h, false);
                }
                reuse = null;
                bool safe = Draw(rec.Svg, bm, w, h, clip, fills, record ? rec.OwnerList : null);
                var r = new RenderRecord
                {
                    Bitmap = bm,
                    Width = w,
                    Height = h,
                    Safe = safe,
                };
                if (record)
                {
                    r.Svg = rec.Svg;
                    r.Fills = fills;
                    r.Owners = rec.Owners;
                    r.OwnerList = rec.OwnerList;
                }
                bm = null;
                fills = null;
                return r;
            }
            catch
            {
                BitmapPool.Return(reuse, false);
                BitmapPool.Return(bm, false);
                if (fills != null)
                {
                    foreach (var x in fills)
                        x.Dispose();
                }
                return null;
            }
        }

        /// <summary>
        /// Draw a document like <see cref="GetValidationRef"/> (same image)
        /// </summary>
        /// <param name="svg">The document</param>
        /// <param name="bm">The bitmap to draw to</param>
        /// <param name="w">The width of the render</param>
        /// <param name="h">The height of the render</param>
        /// <param name="clip">If not empty only these pixels are rendered (the others are undefined)</param>
        /// <param name="fills">The fills are added to this list, may be null</param>
        /// <param name="owners">The elements whose fills are attributed, may be null</param>
        /// <returns>True if the render is safe (see <see cref="RenderRecord.Safe"/>)</returns>
        static bool Draw(SvgDocument svg, Bitmap bm, int w, int h, Rectangle clip, List<FillRecord> fills, List<FillOwner> owners)
        {
            using var g = Graphics.FromImage(bm);
            if (!clip.IsEmpty)
                g.SetClip(clip);
            g.Clear(Color.Red);
            g.FillRectangle(Brushes.Green, 0, 0, w, h >> 1);
            g.Flush(FlushIntention.Sync);
            using var inner = SvgRenderer.FromGraphics(g);
            var rec = new RecordingRenderer(inner, g, new SizeBoundable(w, h), fills, owners);
            svg.Draw(rec);
            g.Flush(FlushIntention.Sync);
            return rec.Safe;
        }

        /// <summary>
        /// Render the document like <see cref="GetValidationRef"/> (same image), recording the fills
        /// </summary>
        /// <param name="doc">The document</param>
        /// <param name="reuse">A bitmap to render into if it has the right size (disposed otherwise), may be null</param>
        /// <param name="clip">If not empty only these pixels are rendered (the others are undefined)</param>
        /// <returns>The render, null if the document can't be rendered</returns>
        static RenderRecord RenderRecorded(XDocument doc, Bitmap reuse, Rectangle clip = default)
        {
            Bitmap bm = null;
            List<FillRecord> fills = null;
            try
            {
                SvgDocument svg;
                using (var ms = new MemoryStream())
                {
                    doc.Save(ms);
                    ms.Position = 0;
                    svg = SvgDocument.Open<SvgDocument>(ms);
                    if (svg == null)
                    {
                        BitmapPool.Return(reuse, false);
                        return null;
                    }
                }
                var owners = new List<FillOwner>();
                var root = doc.Root;
                if ((root == null) || !MapFillRuleElements(root, svg, owners))
                    owners = null;
                GetRender(svg, out var w, out var h);
                if ((reuse != null) && (reuse.Width == w) && (reuse.Height == h))
                {
                    bm = reuse;
                }
                else
                {
                    BitmapPool.Return(reuse, false);
                    bm = BitmapPool.Rent(w, h, false);
                }
                reuse = null;
                fills = new List<FillRecord>();
                var safe = Draw(svg, bm, w, h, clip, fills, owners);
                HashSet<XElement> ownerSet = null;
                if (owners != null)
                {
                    ownerSet = new HashSet<XElement>(owners.Count);
                    foreach (var o in owners)
                        ownerSet.Add(o.X);
                }
                var r = new RenderRecord
                {
                    Bitmap = bm,
                    Svg = svg,
                    Fills = fills,
                    Owners = ownerSet,
                    OwnerList = owners,
                    Width = w,
                    Height = h,
                    Safe = safe,
                };
                bm = null;
                fills = null;
                return r;
            }
            catch
            {
                BitmapPool.Return(reuse, false);
                BitmapPool.Return(bm, false);
                if (fills != null)
                {
                    foreach (var x in fills)
                        x.Dispose();
                }
                return null;
            }
        }

        /// <summary>
        /// A small pool of 32 bit ARGB bitmaps for the renders, shared by all calls (rendering allocates bitmaps of up to 2048 x 2048 pixels).
        /// The pool holds at most <see cref="BitmapPool.MaxClean"/> clean and <see cref="BitmapPool.MaxDirty"/> other bitmaps, they are disposed when the pool
        /// hasn't been used for <see cref="BitmapPool.IdleMs"/> milliseconds.
        /// Clean bitmaps are fully transparent, the pixels of the others are undefined.
        /// </summary>
        /// <summary>
        /// The pixel format of the clean bitmaps (they are only used for coverage, drawing to the native format of GDI+ is faster,
        /// a black fill on a transparent bitmap writes the same alpha as with <see cref="PixelFormat.Format32bppArgb"/>)
        /// </summary>
        const PixelFormat CleanFormat = PixelFormat.Format32bppPArgb;

        static class BitmapPool
        {
            const int MaxClean = 1;
            const int MaxDirty = 2;
            const int IdleMs = 5000;

            static readonly List<(Bitmap Bitmap, bool Clean)> Pool = new(MaxClean + MaxDirty);
            static System.Threading.Timer IdleTimer;
            static long LastUse;

            /// <summary>
            /// Get a bitmap of a size
            /// </summary>
            /// <param name="w">The width</param>
            /// <param name="h">The height</param>
            /// <param name="clean">True to get a fully transparent bitmap</param>
            /// <param name="larger">True to accept a larger bitmap (a new bitmap is also large enough for the pooled bitmaps of the kind, that it will replace)</param>
            public static Bitmap Rent(int w, int h, bool clean, bool larger = false)
            {
                lock (Pool)
                {
                    LastUse = Environment.TickCount64;
                    int mw = w;
                    int mh = h;
                    for (int i = Pool.Count - 1; i >= 0; --i)
                    {
                        var e = Pool[i];
                        if (e.Clean != clean)
                            continue;
                        var bm = e.Bitmap;
                        if (larger)
                        {
                            if ((bm.Width < w) || (bm.Height < h))
                            {
                                mw = Math.Max(mw, bm.Width);
                                mh = Math.Max(mh, bm.Height);
                                continue;
                            }
                        }
                        else
                        {
                            if ((bm.Width != w) || (bm.Height != h))
                                continue;
                        }
                        Pool.RemoveAt(i);
                        return bm;
                    }
                    w = mw;
                    h = mh;
                }
                var n = new Bitmap(w, h, clean ? CleanFormat : PixelFormat.Format32bppArgb);
                if (clean)
                {
                    using var g = Graphics.FromImage(n);
                    g.Clear(Color.Transparent);
                }
                return n;
            }

            /// <summary>
            /// Give a bitmap back to the pool (if the pool is full the oldest bitmap of the kind is disposed)
            /// </summary>
            /// <param name="bm">The bitmap, may be null</param>
            /// <param name="clean">True if the bitmap is fully transparent</param>
            public static void Return(Bitmap bm, bool clean)
            {
                if (bm == null)
                    return;
                if (bm.PixelFormat != (clean ? CleanFormat : PixelFormat.Format32bppArgb))
                {
                    bm.Dispose();
                    return;
                }
                Bitmap drop = null;
                lock (Pool)
                {
                    LastUse = Environment.TickCount64;
                    int count = 0;
                    int oldest = -1;
                    for (int i = 0; i < Pool.Count; ++i)
                    {
                        if (Pool[i].Clean != clean)
                            continue;
                        if (oldest < 0)
                            oldest = i;
                        ++count;
                    }
                    if (count >= (clean ? MaxClean : MaxDirty))
                    {
                        drop = Pool[oldest].Bitmap;
                        Pool.RemoveAt(oldest);
                    }
                    Pool.Add((bm, clean));
                    if (IdleTimer == null)
                        IdleTimer = new System.Threading.Timer(OnIdle, null, IdleMs, IdleMs);
                }
                drop?.Dispose();
            }

            static void OnIdle(Object state)
            {
                lock (Pool)
                {
                    if ((Environment.TickCount64 - LastUse) < IdleMs)
                        return;
                    foreach (var e in Pool)
                        e.Bitmap.Dispose();
                    Pool.Clear();
                    IdleTimer?.Dispose();
                    IdleTimer = null;
                }
            }
        }

        /// <summary>
        /// Compare the pixels of a region of two bitmaps of the same size
        /// </summary>
        static unsafe bool AreEqual(Bitmap a, Bitmap b, Rectangle r)
        {
            if ((a.Width != b.Width) || (a.Height != b.Height))
                return false;
            var al = a.LockBits(r, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                var bl = b.LockBits(r, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                try
                {
                    var rowLen = r.Width * 4;
                    var ap = (byte*)al.Scan0;
                    var bp = (byte*)bl.Scan0;
                    var h = r.Height;
                    for (int i = 0; i < h; ++i)
                    {
                        if (!new ReadOnlySpan<byte>(ap + (long)i * al.Stride, rowLen).SequenceEqual(new ReadOnlySpan<byte>(bp + (long)i * bl.Stride, rowLen)))
                            return false;
                    }
                    return true;
                }
                finally
                {
                    b.UnlockBits(bl);
                }
            }
            finally
            {
                a.UnlockBits(al);
            }
        }

        /// <summary>
        /// The boundable that <see cref="SvgDocument.Draw(Graphics, SizeF?)"/> uses (a rectangle at 0, 0 of the render size)
        /// </summary>
        sealed class SizeBoundable : ISvgBoundable
        {
            public SizeBoundable(float w, float h)
            {
                Size = new SizeF(w, h);
            }

            public PointF Location => PointF.Empty;
            public SizeF Size { get; }
            public RectangleF Bounds => new RectangleF(Location, Size);
        }

        /// <summary>
        /// A renderer that forwards everything to a <see cref="SvgRenderer"/> and records the fills.
        /// The first boundable (the document, set by <see cref="SvgDocument.Draw(ISvgRenderer)"/>) is replaced with the render size,
        /// like <see cref="SvgDocument.Draw(Graphics, SizeF?)"/> does.
        /// </summary>
        sealed class RecordingRenderer : ISvgRenderer, IGraphicsProvider
        {
            public RecordingRenderer(ISvgRenderer inner, Graphics g, ISvgBoundable first, List<FillRecord> fills, List<FillOwner> owners)
            {
                Inner = inner;
                G = g;
                First = first;
                Fills = fills;
                Owners = owners;
            }

            readonly ISvgRenderer Inner;
            readonly Graphics G;
            ISvgBoundable First;
            readonly List<FillRecord> Fills;
            readonly List<FillOwner> Owners;
            /// <summary>
            /// The index in <see cref="Owners"/> to start the next owner search at (fills are usually in document order)
            /// </summary>
            int NextOwner;

            public float DpiY => Inner.DpiY;
            public SmoothingMode SmoothingMode { get => Inner.SmoothingMode; set => Inner.SmoothingMode = value; }
            public Matrix Transform { get => Inner.Transform; set => Inner.Transform = value; }

            public void Dispose()
            {
            }

            /// <summary>
            /// See <see cref="RenderRecord.Safe"/>
            /// </summary>
            public bool Safe = true;

            public void DrawImage(Image image, RectangleF destRect, RectangleF srcRect, GraphicsUnit graphicsUnit)
            {
                Safe = false;
                Inner.DrawImage(image, destRect, srcRect, graphicsUnit);
            }

            public void DrawImage(Image image, RectangleF destRect, RectangleF srcRect, GraphicsUnit graphicsUnit, float opacity)
            {
                Safe = false;
                Inner.DrawImage(image, destRect, srcRect, graphicsUnit, opacity);
            }

            public void DrawImageUnscaled(Image image, Point location)
            {
                Safe = false;
                Inner.DrawImageUnscaled(image, location);
            }

            /// <summary>
            /// The widest pen (in user units) that is considered safe
            /// </summary>
            const float SafePenWidth = 1 << 16;

            public void DrawPath(Pen pen, GraphicsPath path)
            {
                if (Safe)
                {
                    try
                    {
                        var pw = pen.Width;
                        if ((pen.DashStyle != DashStyle.Solid) || (pen.PenType != PenType.SolidColor) || (!float.IsFinite(pw)) || (pw > SafePenWidth) || (!pen.Transform.IsIdentity))
                        {
                            Safe = false;
                        }
                        else
                        {
                            using var t = G.Transform;
                            var e = t.Elements;
                            var scale = Math.Max(Math.Abs(e[0]) + Math.Abs(e[1]), Math.Abs(e[2]) + Math.Abs(e[3]));
                            Safe = TryGetDeviceBounds(path, t, out var b) && float.IsFinite(scale) && IsSafe(b, Math.Max(pw, 1) * scale * 4);
                        }
                    }
                    catch
                    {
                        Safe = false;
                    }
                }
                Inner.DrawPath(pen, path);
            }

            /// <summary>
            /// The recorded element that owns the path (its cached path is the path), null if none
            /// </summary>
            XElement FindOwner(GraphicsPath path)
            {
                var o = Owners;
                if (o == null)
                    return null;
                var c = o.Count;
                var s = NextOwner;
                for (int i = 0; i < c; ++i)
                {
                    var j = s + i;
                    if (j >= c)
                        j -= c;
                    var x = o[j];
                    if (ReferenceEquals(x.GetPath(x.S), path))
                    {
                        NextOwner = j + 1;
                        return x.X;
                    }
                }
                return null;
            }

            public void FillPath(Brush brush, GraphicsPath path)
            {
                var fills = Fills;
                if (fills != null)
                {
                    var f = new FillRecord(path, FindOwner(path), G);
                    fills.Add(f);
                    if (Safe)
                        Safe = f.HaveBounds && IsSafe(f.Bounds, 4);
                }
                else if (Safe)
                {
                    using var t = G.Transform;
                    Safe = TryGetDeviceBounds(path, t, out var bounds) && IsSafe(bounds, 4);
                }
                Inner.FillPath(brush, path);
            }

            public ISvgBoundable GetBoundable() => Inner.GetBoundable();
            public Region GetClip() => Inner.GetClip();
            public ISvgBoundable PopBoundable() => Inner.PopBoundable();
            public void RotateTransform(float fAngle, MatrixOrder order = MatrixOrder.Append) => Inner.RotateTransform(fAngle, order);
            public void ScaleTransform(float sx, float sy, MatrixOrder order = MatrixOrder.Append) => Inner.ScaleTransform(sx, sy, order);

            public void SetBoundable(ISvgBoundable boundable)
            {
                var f = First;
                if (f != null)
                {
                    First = null;
                    boundable = f;
                }
                Inner.SetBoundable(boundable);
            }

            public void SetClip(Region region, CombineMode combineMode = CombineMode.Replace) => Inner.SetClip(region, combineMode);
            public void TranslateTransform(float dx, float dy, MatrixOrder order = MatrixOrder.Append) => Inner.TranslateTransform(dx, dy, order);

            public Graphics GetGraphics() => ((IGraphicsProvider)Inner).GetGraphics();
        }
    }
}
