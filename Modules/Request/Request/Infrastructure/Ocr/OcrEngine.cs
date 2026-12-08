using System.Numerics;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OrtOptions = Microsoft.ML.OnnxRuntime.SessionOptions;

namespace Request.Infrastructure.Ocr;

/// <summary>One recognised text line. Boxes are in the coordinates of <see cref="OcrPage.Image"/>.</summary>
internal sealed record OcrLine(string Text, float Confidence, Vector2[] Box, int Row, string? DropReason = null);

/// <summary>One recognised character and the pixel columns [X0, X1) of the 48 px high line image its CTC frames cover.</summary>
internal readonly record struct CharSpan(string Ch, int X0, int X1);

/// <summary>
/// What the engine read from one page. <see cref="Image"/> is the page as it was read (turned upright
/// and levelled if it needed it), so boxes can be cropped from it directly.
/// </summary>
internal sealed class OcrPage(Raster image, IReadOnlyList<OcrLine> lines, IReadOnlyList<OcrLine> dropped, int rotation)
{
    public Raster Image { get; } = image;

    /// <summary>Lines that passed the confidence/length/spelling filters, in reading order.</summary>
    public IReadOnlyList<OcrLine> Lines { get; } = lines;

    /// <summary>Lines the filters threw away (low confidence, too short, not valid Thai). Used only as evidence.</summary>
    public IReadOnlyList<OcrLine> Dropped { get; } = dropped;

    public int Rotation { get; } = rotation;

    public string Text => string.Join("\n", Lines.GroupBy(l => l.Row).OrderBy(g => g.Key).Select(g => string.Join(" ", g.Select(l => l.Text))));
}

/// <summary>
/// C# port of the iApp OpenThai2.0-OCR-Text runtime (line_engine.py): a PP-OCRv6-tiny DB text-line
/// detector and a Thai CTC line recogniser, both ONNX on the CPU.
///
/// Ported: detector pre/post-processing, line crops, gap splitting, batched recognition, greedy CTC,
/// reading order, sideways / upside-down / skew handling and the line filters. Not ported: the OpenVINO
/// backend, word boxes (nothing here needs them) and the page-join options. The model files are
/// content next to the assembly; the sessions load on first use, not at start-up.
///
/// A page costs a few CPU-seconds. The caller (OcrPreviewQueryHandler) runs it behind <see cref="OcrGate"/>, which lets
/// only Ocr:MaxConcurrent requests read at once; a background job (Hangfire) is the next step for unlimited pages.
/// </summary>
internal sealed class OcrEngine : IDisposable
{
    // det.yml PostProcess
    private const double DetThresh = 0.2, DetBoxThresh = 0.4;
    private const float DetUnclip = 1.4f;

    // line_engine.py DEFAULTS, with config.json's rec overrides
    private const int DetLimit = 1280, DetMinSize = 3, DetMaxCandidates = 3000;
    private const float SplitGap = 1.2f;
    private const int RecHeight = 48, RecMaxWidth = 3200, RecBatch = 16;
    private const float DropBelow = 0.8f, JunkBelow = 0.9f, JunkInvalid = 0.05f;
    private const int MinChars = 2;
    private const int OriSample = 8;
    private const float FlipBelow = 0.8f, FlipMargin = 0.15f, DeskewAbove = 2.5f;

    // PaddleOCR feeds the detector BGR pixels normalised with these (RGB-ordered) constants.
    private static readonly float[] Mean = [0.485f, 0.456f, 0.406f];
    private static readonly float[] Std = [0.229f, 0.224f, 0.225f];

    private readonly Lazy<Models> _models;

    private sealed record Models(InferenceSession Det, InferenceSession Rec, string DetInput, string RecInput, string[] Chars);

    public OcrEngine() : this(Path.Combine(AppContext.BaseDirectory, "Infrastructure", "Ocr", "Model"))
    {
    }

    public OcrEngine(string modelDirectory)
    {
        _models = new Lazy<Models>(() => Load(modelDirectory), LazyThreadSafetyMode.ExecutionAndPublication);
    }

    private static Models Load(string dir)
    {
        // Intra-op threads are kept small: one page is already parallel across lines, and the API
        // process serves other requests.
        OrtOptions Options()
        {
            var o = new OrtOptions
            {
                IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 4),
                InterOpNumThreads = 1,
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR,
            };
            o.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
            return o;
        }

        var det = new InferenceSession(Path.Combine(dir, "det.onnx"), Options());
        var rec = new InferenceSession(Path.Combine(dir, "rec.onnx"), Options());

        // CTC classes: 0 = blank, then the dictionary, then the space PaddleOCR appends.
        var dict = File.ReadAllText(Path.Combine(dir, "rec_dict.txt")).Replace("\r\n", "\n").Split('\n').Where(c => c.Length > 0);
        string[] chars = ["", .. dict, " "];
        return new Models(det, rec, det.InputNames[0], rec.InputNames[0], chars);
    }

    public void Dispose()
    {
        if (!_models.IsValueCreated) return;
        _models.Value.Det.Dispose();
        _models.Value.Rec.Dispose();
    }

    // ── Page ─────────────────────────────────────────────────────────────────

    /// <param name="orientation">
    /// Turn sideways / upside-down pages upright and straighten tilted ones. Off for small crops whose
    /// orientation is known (the rotated margin strip).
    /// </param>
    public OcrPage ReadPage(Raster image, bool orientation = true, CancellationToken cancellationToken = default)
    {
        // Checked between the engine's steps (a step itself runs to its end): a page takes seconds, so an aborted
        // request stops at the next step boundary instead of at the next page.
        cancellationToken.ThrowIfCancellationRequested();
        var img = image;
        var boxes = Detect(img);
        cancellationToken.ThrowIfCancellationRequested();
        if (boxes.Count == 0 && img.Height <= 200 && img.Width >= 1.5 * img.Height)
        {
            // Nothing found in a small line-shaped image: it is a single field crop, read it as one line.
            boxes = [[new(0, 0), new(img.Width - 1, 0), new(img.Width - 1, img.Height - 1), new(0, img.Height - 1)]];
        }

        var rotation = 0;
        if (orientation)
        {
            var k = Sideways(img, boxes);
            if (k != 0)
            {
                img = img.Rot90(k);
                boxes = Detect(img);
                cancellationToken.ThrowIfCancellationRequested();
                rotation = k == -1 ? 90 : 270;
            }

            var skew = ReadingOrder.PageSkew(boxes);
            if (Math.Abs(skew) >= DeskewAbove)
            {
                img = img.Deskew(skew);
                boxes = Detect(img);
                cancellationToken.ThrowIfCancellationRequested();
            }
        }

        var page = ReadBoxesAsPage(img, boxes);
        cancellationToken.ThrowIfCancellationRequested();
        if (orientation && rotation == 0 && UpsideDown(img, page))
        {
            img = img.Rot90(2);
            boxes = Detect(img);
            rotation = 180;
            page = ReadBoxesAsPage(img, boxes);
        }

        return Assemble(img, page, rotation);
    }

    /// <summary>Recognise a crop as one text line, with no detection step.</summary>
    public (string Text, float Confidence) RecognizeLine(Raster crop)
    {
        var (text, conf) = Recognize([crop])[0];
        return (ThaiText.FixScripts(ThaiText.Canonical(text)), conf);
    }

    /// <summary>
    /// Recognise one detected line box on its own and keep where each character sits. The positions are the CTC
    /// frames (8 px of the 48 px high <c>Line</c> image each), so they are coarse: enough to find the gap between two
    /// digit groups, not to cut a glyph.
    /// </summary>
    public (string Text, IReadOnlyList<CharSpan> Spans, Raster Line) ReadLineSpans(Raster page, Vector2[] box)
    {
        var crop = CropLine(page, box);
        var spans = new List<CharSpan>[1];
        var text = Recognize([crop], spans)[0].Text;
        return (text, spans[0], LineImage(crop));
    }

    private sealed record PageRead(List<List<int>> Rows, List<(string Text, float Conf)> Rec, List<Vector2[]> Boxes, double Angle);

    /// <summary>
    /// Each detected line is first cut at wide blank stretches (two columns the detector merged across a
    /// gutter). The pieces replace the line only if every piece reads confidently AND together they read
    /// at least 90 % of the characters the whole line does; otherwise the line is read whole.
    /// </summary>
    private PageRead ReadBoxesAsPage(Raster img, List<Vector2[]> boxes)
    {
        var groups = boxes.Select(b => SplitOne(img, b, SplitGap)).ToList();
        var changed = boxes.Select((b, i) => groups[i].Count > 1 || !ReferenceEquals(groups[i][0], b)).ToList();
        var pieces = groups.SelectMany(g => g).ToList();
        var whole = boxes.Where((_, i) => changed[i]).ToList();
        var res = ReadBoxes(img, [.. pieces, .. whole]);

        var final = new List<Vector2[]>();
        var rec = new List<(string, float)>();
        int k = 0, e = pieces.Count;
        for (var i = 0; i < boxes.Count; i++)
        {
            var g = groups[i];
            var r = res.Skip(k).Take(g.Count).ToList();
            k += g.Count;
            if (changed[i])
            {
                var alt = res[e++];
                var nPieces = r.Sum(x => x.Text.Replace(" ", "").Length);
                if (r.Min(x => x.Conf) < DropBelow || nPieces < 0.9 * alt.Text.Replace(" ", "").Length)
                {
                    final.Add(boxes[i]);
                    rec.Add(alt);
                    continue;
                }
            }

            final.AddRange(g);
            rec.AddRange(r);
        }

        var angle = ReadingOrder.PageSkew(final);
        var rows = ReadingOrder.Order(final, angle, rec.Select(x => x.Item1).ToList());
        return new PageRead(rows, rec, final, angle);
    }

    private static OcrPage Assemble(Raster img, PageRead page, int rotation)
    {
        var kept = new List<OcrLine>();
        var dropped = new List<OcrLine>();
        var frag = Fragments(page.Boxes, page.Rec);

        for (var ri = 0; ri < page.Rows.Count; ri++)
        foreach (var i in page.Rows[ri])
        {
            if (frag.Contains(i)) continue;
            var (raw, conf) = page.Rec[i];
            var text = ThaiText.FixScripts(ThaiText.Canonical(raw));
            string? reason = null;
            if (text.Length == 0) reason = "empty";
            else if (conf < DropBelow) reason = "low_confidence";
            else if (text.Replace(" ", "").Length < MinChars) reason = "too_short";
            else if (conf < JunkBelow && ThaiText.InvalidShare(text) > JunkInvalid) reason = "invalid_thai";

            var line = new OcrLine(text, conf, page.Boxes[i], ri, reason);
            (reason is null ? kept : dropped).Add(line);
        }

        return new OcrPage(img, kept, dropped, rotation);
    }

    // ── Detection ────────────────────────────────────────────────────────────

    private List<Vector2[]> Detect(Raster img)
    {
        int h0 = img.Height, w0 = img.Width;
        // A white border so text touching the edge still gets a closed region, then the long side scaled
        // to the detector's working size in both directions (as PaddleOCR's resize_long does).
        var pad = Math.Max(8, (int)(0.05 * Math.Min(h0, w0)));
        var padded = img.Pad(pad);
        int h = padded.Height, w = padded.Width;
        var s = Math.Min(DetLimit / (double)Math.Max(h, w), 4.0);
        var rh = Math.Max(32, (int)Math.Round(h * s / 32) * 32);
        var rw = Math.Max(32, (int)Math.Round(w * s / 32) * 32);
        var small = padded.Resize(rw, rh);

        var input = new float[3 * rh * rw];
        var plane = rh * rw;
        for (var p = 0; p < plane; p++)
        for (var c = 0; c < 3; c++)
            input[c * plane + p] = (small.Data[p * 3 + (2 - c)] / 255f - Mean[c]) / Std[c]; // channel c is B, G, R

        var m = _models.Value;
        float[] prob;
        using (var results = m.Det.Run([NamedOnnxValue.CreateFromTensor(m.DetInput, new DenseTensor<float>(input, [1, 3, rh, rw]))]))
            prob = results[0].AsTensor<float>().ToArray();

        var bitmap = new bool[plane];
        for (var i = 0; i < plane; i++) bitmap[i] = prob[i] > DetThresh;

        double sx = (double)w / rw, sy = (double)h / rh;
        var boxes = new List<Vector2[]>();
        var candidates = 0;
        foreach (var hull in OcrGeometry.ComponentHulls(bitmap, rw, rh))
        {
            if (candidates++ >= DetMaxCandidates) break;
            var (raw, side) = OcrGeometry.MinAreaRect(hull);
            var box = OcrGeometry.OrderPoints(raw);
            if (side < DetMinSize || OcrGeometry.BoxScore(prob, rw, rh, box) < DetBoxThresh) continue;

            var grown = OcrGeometry.Unclip(box, DetUnclip);
            if (grown is null || grown.Value.Side < DetMinSize + 2) continue;

            var outBox = grown.Value.Box.Select(p => new Vector2(
                (float)Math.Clamp(p.X * sx - pad, 0, w0 - 1),
                (float)Math.Clamp(p.Y * sy - pad, 0, h0 - 1))).ToArray();
            if (outBox.Max(p => p.X) - outBox.Min(p => p.X) >= 2 && outBox.Max(p => p.Y) - outBox.Min(p => p.Y) >= 2)
                boxes.Add(outBox);
        }

        return boxes;
    }

    // ── Crops ────────────────────────────────────────────────────────────────

    /// <summary>The quad straightened into a w x h line image (colour in, colour out).</summary>
    private static Raster CropLine(Raster page, Vector2[] box)
    {
        var w = Math.Max(1, (int)Math.Max((box[0] - box[1]).Length(), (box[2] - box[3]).Length()));
        var h = Math.Max(1, (int)Math.Max((box[0] - box[3]).Length(), (box[1] - box[2]).Length()));
        return page.WarpQuad(box, w, h);
    }

    /// <summary>Dark text on white from any line crop: each column's own background is subtracted.</summary>
    private static Raster Flatten(Raster g)
    {
        int h = g.Height, w = g.Width;
        var k = Math.Max(2, h / 6);
        var bg = new byte[w];
        var col = new List<byte>(2 * k);
        for (var x = 0; x < w; x++)
        {
            col.Clear();
            for (var y = 0; y < k; y++) col.Add(g.Data[y * w + x]);
            for (var y = h - k; y < h; y++) col.Add(g.Data[y * w + x]);
            col.Sort();
            bg[x] = col.Count % 2 == 1 ? col[col.Count / 2] : (byte)((col[col.Count / 2 - 1] + col[col.Count / 2]) / 2);
        }

        // 1-D median of the background along the line, window ~ the crop height, edge repeated
        var win = Math.Max(3, Math.Min(h | 1, 255));
        var bg2 = MedianFilter(bg, win);

        var d = new byte[g.Data.Length];
        var hist = new int[256];
        for (var y = 0; y < h; y++)
        for (var x = 0; x < w; x++)
        {
            var v = (byte)Math.Abs(g.Data[y * w + x] - bg2[x]);
            d[y * w + x] = v;
            hist[v]++;
        }

        // 98th percentile of the differences sets the contrast stretch
        var total = (long)h * w;
        long cum = 0;
        var hi = 255;
        for (var i = 0; i < 256; i++)
        {
            cum += hist[i];
            if (cum >= 0.98 * total)
            {
                hi = i;
                break;
            }
        }

        var scale = 255f / Math.Max(hi, 24f);
        for (var i = 0; i < d.Length; i++)
            d[i] = (byte)(255 - Math.Clamp(d[i] * scale, 0f, 255f));
        return new Raster(w, h, 1, d);
    }

    private static byte[] MedianFilter(byte[] src, int window)
    {
        var half = window / 2;
        var res = new byte[src.Length];
        var hist = new int[256];
        for (var i = -half; i <= half; i++) hist[src[Math.Clamp(i, 0, src.Length - 1)]]++;
        for (var x = 0; x < src.Length; x++)
        {
            int acc = 0, v = 0;
            while ((acc += hist[v]) <= half) v++;
            res[x] = (byte)v;
            hist[src[Math.Clamp(x - half, 0, src.Length - 1)]]--;
            hist[src[Math.Clamp(x + half + 1, 0, src.Length - 1)]]++;
        }

        return res;
    }

    /// <summary>
    /// One line box -> its pieces between blank stretches of at least <paramref name="ratio"/> x its
    /// height, with such a stretch trimmed off either end. Returns the box itself when nothing is cut.
    /// </summary>
    private static List<Vector2[]> SplitOne(Raster page, Vector2[] b, float ratio)
    {
        var c = CropLine(page, b);
        int h = c.Height, w = c.Width;
        if (w < 4 * h || h < 4) return [b];

        var flat = Flatten(c.Gray);
        var ink = new bool[w];
        for (var x = 0; x < w; x++)
        for (var y = 0; y < h; y++)
            if (flat.Data[y * w + x] < 128)
            {
                ink[x] = true;
                break;
            }

        var segs = new List<(int, int)>();
        int? start = null;
        var blank = 0;
        for (var x = 0; x < w; x++)
        {
            if (ink[x])
            {
                if (start is null) start = x;
                else if (blank >= ratio * h)
                {
                    segs.Add((start.Value, x - blank));
                    start = x;
                }

                blank = 0;
            }
            else if (start is not null) blank++;
        }

        if (start is not null) segs.Add((start.Value, w - blank));
        if (segs.Count == 0 || (segs.Count == 1 && segs[0].Item1 < ratio * h && w - segs[0].Item2 < ratio * h))
            return [b];

        var top = b[1] - b[0];
        var bot = b[2] - b[3];
        var pad = 0.15f * h;
        var pieces = new List<Vector2[]>();
        foreach (var (x0, x1) in segs)
        {
            var t0 = Math.Max(0f, (x0 - pad) / w);
            var t1 = Math.Min(1f, (x1 + pad) / w);
            pieces.Add([b[0] + t0 * top, b[0] + t1 * top, b[3] + t1 * bot, b[3] + t0 * bot]);
        }

        return pieces;
    }

    // ── Recognition ──────────────────────────────────────────────────────────

    /// <summary>
    /// Recognise every box. A box taller than wide is either a vertical run of text or one tall character,
    /// so it is read as cut and turned both ways, and the most confident reading kept.
    /// </summary>
    private List<(string Text, float Conf)> ReadBoxes(Raster page, List<Vector2[]> boxes)
    {
        var raw = boxes.Select(b => CropLine(page, b)).ToList();
        var tall = Enumerable.Range(0, raw.Count).Where(n => raw[n].Height >= 1.5 * raw[n].Width).ToList();
        var inputs = new List<Raster>(raw);
        foreach (var k in new[] { 1, -1 })
            inputs.AddRange(tall.Select(n => raw[n].Rot90(k)));

        var res = Recognize(inputs);
        var output = res.Take(raw.Count).ToList();
        for (var j = 0; j < tall.Count; j++)
        foreach (var alt in new[] { res[raw.Count + j], res[raw.Count + tall.Count + j] })
            if (alt.Conf > output[tall[j]].Conf)
                output[tall[j]] = alt;
        return output;
    }

    /// <summary>Greedy CTC over batches of crops grouped by width. Crops are resized to 48 px high in colour, then greyed and flattened.</summary>
    private List<(string Text, float Conf)> Recognize(IReadOnlyList<Raster> crops, List<CharSpan>[]? spans = null)
    {
        var m = _models.Value;
        var flat = crops.Select(LineImage).ToList();
        var ratios = flat.Select(cr => cr.Width / (double)Math.Max(cr.Height, 1)).ToList();
        var order = Enumerable.Range(0, flat.Count).OrderBy(i => ratios[i]).ToList();
        var output = new (string, float)[flat.Count];

        for (var b = 0; b < order.Count; b += RecBatch)
        {
            var idx = order.Skip(b).Take(RecBatch).ToList();
            var width = Math.Min(RecMaxWidth, Math.Max(16, (int)Math.Ceiling(RecHeight * idx.Max(i => ratios[i]))));
            var batch = new float[idx.Count * 3 * RecHeight * width]; // 0 = mid-grey after normalising
            for (var n = 0; n < idx.Count; n++)
            {
                var rw = Math.Min(width, Math.Max(1, (int)Math.Ceiling(RecHeight * ratios[idx[n]])));
                var im = flat[idx[n]].Resize(rw, RecHeight);
                for (var c = 0; c < 3; c++)
                for (var y = 0; y < RecHeight; y++)
                for (var x = 0; x < rw; x++)
                    batch[((n * 3 + c) * RecHeight + y) * width + x] = (im.Data[y * rw + x] / 255f - 0.5f) / 0.5f;
            }

            using var results = m.Rec.Run([NamedOnnxValue.CreateFromTensor(m.RecInput, new DenseTensor<float>(batch, [idx.Count, 3, RecHeight, width]))]);
            var probs = results[0].AsTensor<float>();
            var t = probs.Dimensions[1];
            var classes = probs.Dimensions[2];
            var flatProbs = probs.ToArray();
            for (var n = 0; n < idx.Count; n++)
            {
                var frames = spans is null ? null : new List<CharSpan>();
                output[idx[n]] = Ctc(flatProbs, n * t * classes, t, classes, m.Chars, frames);
                if (frames is not null)
                {
                    var stride = width / (double)t;
                    spans![idx[n]] = [.. frames.Select(f => new CharSpan(f.Ch, (int)(f.X0 * stride), (int)Math.Ceiling(f.X1 * stride)))];
                }
            }
        }

        return [.. output];
    }

    /// <summary>
    /// The crop at the recogniser's height in colour, then greyed and flattened (dark text on white), squeezed to the
    /// recogniser's maximum width if it is wider. This is exactly the image the model sees, so the columns of
    /// <see cref="CharSpan"/> index it directly.
    /// </summary>
    internal static Raster LineImage(Raster crop)
    {
        var flat = Flatten(crop.Resize((int)Math.Ceiling(RecHeight * crop.Width / (double)Math.Max(crop.Height, 1)), RecHeight).Gray);
        return flat.Width > RecMaxWidth ? flat.Resize(RecMaxWidth, RecHeight) : flat;
    }

    /// <summary>
    /// Collapse repeats, drop blanks; confidence is the mean over the kept characters. With <paramref name="spans"/>
    /// each kept character is also added with the frames [X0, X1) it was the best class in (frame numbers, not pixels).
    /// </summary>
    internal static (string Text, float Confidence) Ctc(float[] p, int offset, int steps, int classes, string[] chars, List<CharSpan>? spans = null)
    {
        var sb = new System.Text.StringBuilder();
        double sum = 0;
        var n = 0;
        int prev = -1;
        var lastAppended = false;
        for (var t = 0; t < steps; t++)
        {
            int best = 0;
            var conf = float.MinValue;
            var row = offset + t * classes;
            for (var c = 0; c < classes; c++)
                if (p[row + c] > conf)
                {
                    conf = p[row + c];
                    best = c;
                }

            if (best == prev)
            {
                // the same character carries on: widen its span (only if it was appended, not a blank or an unknown class)
                if (lastAppended && spans is not null) spans[^1] = spans[^1] with { X1 = t + 1 };
            }
            else
            {
                lastAppended = best != 0 && best < chars.Length;
                if (best != 0)
                {
                    if (lastAppended)
                    {
                        sb.Append(chars[best]);
                        spans?.Add(new CharSpan(chars[best], t, t + 1));
                    }

                    sum += conf;
                    n++;
                }
            }

            prev = best;
        }

        return (sb.ToString(), n == 0 ? 0f : (float)(sum / n));
    }

    // ── Orientation and fragments ────────────────────────────────────────────

    /// <summary>+1 for a box at least <paramref name="ratio"/> times taller than wide, -1 for one that much wider than tall.</summary>
    private static int Vertical(Vector2[] box, float ratio)
    {
        float w = (box[0] - box[1]).Length(), h = (box[0] - box[3]).Length();
        return h >= ratio * Math.Max(w, 1f) ? 1 : w >= ratio * Math.Max(h, 1f) ? -1 : 0;
    }

    /// <summary>np.rot90 k that turns a sideways page upright, 0 if it is not sideways (most lines run vertically).</summary>
    private int Sideways(Raster img, List<Vector2[]> boxes)
    {
        var votes = boxes.Select(b => Vertical(b, 2f)).ToList();
        var vert = boxes.Where((_, i) => votes[i] == 1).OrderByDescending(b => (b[0] - b[3]).Length()).ToList();
        if (vert.Count < 3 || vert.Count <= votes.Count(v => v == -1)) return 0;

        var raw = vert.Take(OriSample).Select(b => CropLine(img, b)).ToList();
        var res = Recognize([.. raw.Select(c => c.Rot90(1)), .. raw.Select(c => c.Rot90(-1))]);
        var ccw = res.Take(raw.Count).Sum(r => r.Conf);
        var cw = res.Skip(raw.Count).Sum(r => r.Conf);
        return ccw > cw ? 1 : -1;
    }

    /// <summary>Only for a page that reads badly: do its longest lines read better turned 180 degrees?</summary>
    private bool UpsideDown(Raster img, PageRead page)
    {
        var confs = page.Rec.Where(r => r.Text.Length >= 2).Select(r => (double)r.Conf).OrderBy(c => c).ToList();
        if (confs.Count < 3) return false;
        var median = confs.Count % 2 == 1 ? confs[confs.Count / 2] : (confs[confs.Count / 2 - 1] + confs[confs.Count / 2]) / 2;
        if (median >= FlipBelow) return false;

        var idx = Enumerable.Range(0, page.Boxes.Count)
            .Where(i => Vertical(page.Boxes[i], 2f) == -1)
            .OrderByDescending(i => (page.Boxes[i][0] - page.Boxes[i][1]).Length())
            .Take(OriSample).ToList();
        if (idx.Count < 3) return false;

        var up = idx.Average(i => page.Rec[i].Conf);
        var flipped = Recognize([.. idx.Select(i => CropLine(img, page.Boxes[i]).Rot90(2))]);
        return flipped.Average(r => r.Conf) > up + FlipMargin;
    }

    /// <summary>
    /// Boxes that are pieces of a neighbouring line (a stacked mark or a tail detected on its own): at most
    /// 3 characters, under 35 % of the page's line height, touching a full-height line above or below.
    /// Read alone they come out as junk.
    /// </summary>
    private static HashSet<int> Fragments(List<Vector2[]> boxes, List<(string Text, float Conf)> rec)
    {
        var result = new HashSet<int>();
        if (boxes.Count < 3) return result;

        var hs = boxes.Select(b => (b[0] - b[3]).Length()).ToList();
        var hmed = ReadingOrder.LineHeight(boxes);
        for (var i = 0; i < boxes.Count; i++)
        {
            if (hs[i] >= 0.35f * hmed || rec[i].Text.Replace(" ", "").Length > 3) continue;
            var b = boxes[i];
            float x0 = b.Min(p => p.X), x1 = b.Max(p => p.X), y0 = b.Min(p => p.Y), y1 = b.Max(p => p.Y);
            for (var j = 0; j < boxes.Count; j++)
            {
                if (j == i || hs[j] < 0.6f * hmed) continue;
                var c = boxes[j];
                if (c.Min(p => p.X) <= x1 && x0 <= c.Max(p => p.X) &&
                    Math.Min(Math.Abs(y0 - c.Max(p => p.Y)), Math.Abs(c.Min(p => p.Y) - y1)) <= 0.5f * hmed)
                {
                    result.Add(i);
                    break;
                }
            }
        }

        return result;
    }
}
