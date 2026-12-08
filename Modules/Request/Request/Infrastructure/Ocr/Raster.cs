using System.Numerics;
using SkiaSharp;

namespace Request.Infrastructure.Ocr;

/// <summary>
/// An 8-bit image held in a plain array: 1 channel (grey) or 3 (RGB, interleaved).
///
/// The OCR port needs a handful of pixel operations (bilinear resize, quarter turns, a small rotation,
/// grey conversion). Doing them here keeps the engine free of OpenCV, which would ship a native binary
/// the IIS server does not have; SkiaSharp is used only to decode and to encode the JPEG crops.
/// </summary>
internal sealed class Raster(int width, int height, int channels, byte[] data)
{
    public int Width { get; } = width;
    public int Height { get; } = height;
    public int Channels { get; } = channels;
    public byte[] Data { get; } = data;

    private Raster? _gray;

    public Raster(int width, int height, int channels) : this(width, height, channels, new byte[width * height * channels])
    {
    }

    /// <summary>Grey version (cached): OpenCV's BGR2GRAY, bit for bit.</summary>
    public Raster Gray
    {
        get
        {
            if (Channels == 1) return this;
            if (_gray is not null) return _gray;
            var g = new byte[Width * Height];
            for (int i = 0, j = 0; i < g.Length; i++, j += 3)
                g[i] = (byte)((Data[j] * 4899 + Data[j + 1] * 9617 + Data[j + 2] * 1868 + 8192) >> 14); // cv2 BGR2GRAY, fixed point
            return _gray = new Raster(Width, Height, 1, g);
        }
    }

    /// <summary>Bilinear sample with the edge pixel repeated outside (OpenCV BORDER_REPLICATE).</summary>
    public float Sample(float x, float y, int c = 0)
    {
        x = Math.Clamp(x, 0, Width - 1);
        y = Math.Clamp(y, 0, Height - 1);
        int x0 = (int)x, y0 = (int)y;
        int x1 = Math.Min(x0 + 1, Width - 1), y1 = Math.Min(y0 + 1, Height - 1);
        float fx = x - x0, fy = y - y0;
        float Px(int xx, int yy) => Data[(yy * Width + xx) * Channels + c];
        var top = Px(x0, y0) + (Px(x1, y0) - Px(x0, y0)) * fx;
        var bot = Px(x0, y1) + (Px(x1, y1) - Px(x0, y1)) * fx;
        return top + (bot - top) * fy;
    }

    // cv2's 8-bit bicubic tables: 32 x 32 sub-pixel positions, 16 taps each, weights in 15-bit fixed point
    // (built once, exactly as OpenCV's initInterTab2D does, including the fix-up that makes each set sum to 2^15).
    private static readonly short[] CubicTable = BuildCubicTable();

    private static short[] BuildCubicTable()
    {
        const float a = -0.75f;
        static void Weights(float x, float[] c)
        {
            c[0] = ((a * (x + 1) - 5 * a) * (x + 1) + 8 * a) * (x + 1) - 4 * a;
            c[1] = ((a + 2) * x - (a + 3)) * x * x + 1;
            c[2] = ((a + 2) * (1 - x) - (a + 3)) * (1 - x) * (1 - x) + 1;
            c[3] = 1.0f - c[0] - c[1] - c[2];
        }

        var table = new short[32 * 32 * 16];
        float[] wy = new float[4], wx = new float[4];
        for (var i = 0; i < 32; i++)
        {
            Weights(i / 32f, wy);
            for (var j = 0; j < 32; j++)
            {
                Weights(j / 32f, wx);
                var t = (i * 32 + j) * 16;
                var sum = 0;
                for (var k1 = 0; k1 < 4; k1++)
                for (var k2 = 0; k2 < 4; k2++)
                {
                    var v = (short)Math.Clamp((int)Math.Round(wy[k1] * wx[k2] * 32768f, MidpointRounding.ToEven), short.MinValue, short.MaxValue);
                    table[t + k1 * 4 + k2] = v;
                    sum += v;
                }

                if (sum == 32768) continue;
                int mk = 10, bigK = 10; // centre taps start at index 2*4+2
                for (var k1 = 2; k1 < 4; k1++)
                for (var k2 = 2; k2 < 4; k2++)
                {
                    var idx = k1 * 4 + k2;
                    if (table[t + idx] < table[t + mk]) mk = idx;
                    else if (table[t + idx] > table[t + bigK]) bigK = idx;
                }

                var diff = sum - 32768;
                if (diff < 0) table[t + bigK] = (short)(table[t + bigK] - diff);
                else table[t + mk] = (short)(table[t + mk] - diff);
            }
        }

        return table;
    }

    /// <summary>
    /// The quad straightened into a w x h image: cv2.getPerspectiveTransform + warpPerspective(INTER_CUBIC,
    /// BORDER_REPLICATE). OpenCV rounds source positions to 1/32 pixel and blends 16 taps with fixed-point
    /// weights; doing the same keeps every crop identical to the Python reference. For a rectangle the
    /// perspective map is affine, so the source position is origin + x/w * top edge + y/h * left edge.
    /// </summary>
    public Raster WarpQuad(Vector2[] box, int w, int h)
    {
        var ch = Channels;
        var du = new Vector2d(box[1].X - box[0].X, box[1].Y - box[0].Y);
        var dv = new Vector2d(box[3].X - box[0].X, box[3].Y - box[0].Y);
        var dst = new byte[w * h * ch];
        var table = CubicTable;
        for (var y = 0; y < h; y++)
        for (var x = 0; x < w; x++)
        {
            var px = box[0].X + du.X * x / w + dv.X * y / h;
            var py = box[0].Y + du.Y * x / w + dv.Y * y / h;
            var fxp = (int)Math.Round(px * 32, MidpointRounding.ToEven);
            var fyp = (int)Math.Round(py * 32, MidpointRounding.ToEven);
            int sx = fxp >> 5, sy = fyp >> 5;
            var t = (((fyp & 31) * 32) + (fxp & 31)) * 16;
            for (var c = 0; c < ch; c++)
            {
                var v = 0;
                for (var k1 = 0; k1 < 4; k1++)
                {
                    var row = Math.Clamp(sy - 1 + k1, 0, Height - 1) * Width;
                    for (var k2 = 0; k2 < 4; k2++)
                        v += Data[(row + Math.Clamp(sx - 1 + k2, 0, Width - 1)) * ch + c] * table[t + k1 * 4 + k2];
                }

                dst[(y * w + x) * ch + c] = (byte)Math.Clamp((v + (1 << 14)) >> 15, 0, 255);
            }
        }

        return new Raster(w, h, ch, dst);
    }

    private readonly record struct Vector2d(double X, double Y);

    /// <summary>
    /// cv2.resize(INTER_LINEAR) for 8-bit images, bit for bit: half-pixel centres, edge pixels repeated, and
    /// OpenCV 4.x's fixed-point arithmetic (weights scaled by 2048 in both passes; the vertical pass is the SIMD
    /// form: each row term shifted down by 4, multiplied, shifted by 16, summed and rounded by 2).
    /// A float version differs by one grey level on ~2 % of pixels, and that alone moves detector box edges
    /// by a few pixels, so the text read differs line by line from the Python reference.
    /// </summary>
    public Raster Resize(int newWidth, int newHeight)
    {
        newWidth = Math.Max(1, newWidth);
        newHeight = Math.Max(1, newHeight);
        if (newWidth == Width && newHeight == Height) return this;

        const int One = 2048; // INTER_RESIZE_COEF_SCALE
        var ch = Channels;

        // per output column: source column and the two weights (OpenCV computes fx in float32)
        var xs = new int[newWidth];
        var xw0 = new int[newWidth];
        var xw1 = new int[newWidth];
        var scaleX = (double)Width / newWidth;
        for (var x = 0; x < newWidth; x++)
        {
            var fx = (float)((x + 0.5) * scaleX - 0.5);
            var sx = (int)Math.Floor(fx);
            fx -= sx;
            if (sx < 0) (fx, sx) = (0, 0);
            if (sx >= Width - 1) (fx, sx) = (0, Width - 1);
            xs[x] = sx;
            xw0[x] = (int)Math.Round((1f - fx) * One, MidpointRounding.ToEven);
            xw1[x] = (int)Math.Round(fx * One, MidpointRounding.ToEven);
        }

        var dst = new byte[newWidth * newHeight * ch];
        var scaleY = (double)Height / newHeight;
        var rowA = new int[newWidth * ch];
        var rowB = new int[newWidth * ch];
        var cachedA = -1;
        var cachedB = -1;

        int[] Horizontal(int srcRow, int[] buffer)
        {
            var o = srcRow * Width * ch;
            for (var x = 0; x < newWidth; x++)
            {
                var i0 = o + xs[x] * ch;
                var i1 = o + Math.Min(xs[x] + 1, Width - 1) * ch;
                for (var c = 0; c < ch; c++)
                    buffer[x * ch + c] = Data[i0 + c] * xw0[x] + Data[i1 + c] * xw1[x];
            }

            return buffer;
        }

        for (var y = 0; y < newHeight; y++)
        {
            var fy = (float)((y + 0.5) * scaleY - 0.5);
            var sy = (int)Math.Floor(fy);
            fy -= sy;
            if (sy < 0) (fy, sy) = (0, 0);
            if (sy >= Height - 1) (fy, sy) = (0, Height - 1);
            var wy0 = (int)Math.Round((1f - fy) * One, MidpointRounding.ToEven);
            var wy1 = (int)Math.Round(fy * One, MidpointRounding.ToEven);
            var sy1 = Math.Min(sy + 1, Height - 1);

            // reuse the horizontal pass of rows already computed for the previous output row
            if (cachedA != sy)
            {
                if (cachedB == sy) (rowA, rowB, cachedA, cachedB) = (rowB, rowA, cachedB, -1);
                else { Horizontal(sy, rowA); cachedA = sy; }
            }

            if (cachedB != sy1) { Horizontal(sy1, rowB); cachedB = sy1; }

            var d = y * newWidth * ch;
            for (var i = 0; i < newWidth * ch; i++)
                dst[d + i] = (byte)Math.Clamp(((((rowA[i] >> 4) * wy0) >> 16) + (((rowB[i] >> 4) * wy1) >> 16) + 2) >> 2, 0, 255);
        }

        return new Raster(newWidth, newHeight, ch, dst);
    }

    /// <summary>
    /// Black and white by Otsu's threshold on the grey image (ink black, paper white), as a 3-channel image.
    /// Used to read the hatched deed-number box, where the hatching is fainter than the digits.
    /// </summary>
    public Raster Otsu()
    {
        var g = Gray;
        var hist = new long[256];
        foreach (var v in g.Data) hist[v]++;

        double total = g.Data.Length, sumAll = 0;
        for (var i = 0; i < 256; i++) sumAll += i * (double)hist[i];

        double bestVariance = -1, sumBack = 0, weightBack = 0;
        var threshold = 127;
        for (var t = 0; t < 256; t++)
        {
            weightBack += hist[t];
            if (weightBack == 0) continue;
            var weightFore = total - weightBack;
            if (weightFore == 0) break;
            sumBack += t * (double)hist[t];
            var meanBack = sumBack / weightBack;
            var meanFore = (sumAll - sumBack) / weightFore;
            var variance = weightBack * weightFore * (meanBack - meanFore) * (meanBack - meanFore);
            if (variance > bestVariance)
            {
                bestVariance = variance;
                threshold = t;
            }
        }

        var data = new byte[g.Data.Length * 3];
        for (var i = 0; i < g.Data.Length; i++)
            data[i * 3] = data[i * 3 + 1] = data[i * 3 + 2] = g.Data[i] > threshold ? (byte)255 : (byte)0;
        return new Raster(Width, Height, 3, data);
    }

    /// <summary>Copy of [x0,x1) x [y0,y1), clamped to the image.</summary>
    public Raster Crop(int x0, int y0, int x1, int y1)
    {
        x0 = Math.Clamp(x0, 0, Width - 1);
        y0 = Math.Clamp(y0, 0, Height - 1);
        x1 = Math.Clamp(x1, x0 + 1, Width);
        y1 = Math.Clamp(y1, y0 + 1, Height);
        int w = x1 - x0, h = y1 - y0, ch = Channels;
        var dst = new byte[w * h * ch];
        for (var y = 0; y < h; y++)
            Buffer.BlockCopy(Data, ((y0 + y) * Width + x0) * ch, dst, y * w * ch, w * ch);
        return new Raster(w, h, ch, dst);
    }

    /// <summary>White (or <paramref name="fill"/>) border on every side.</summary>
    public Raster Pad(int pad, byte fill = 255)
    {
        int w = Width + 2 * pad, h = Height + 2 * pad, ch = Channels;
        var dst = new byte[w * h * ch];
        Array.Fill(dst, fill);
        for (var y = 0; y < Height; y++)
            Buffer.BlockCopy(Data, y * Width * ch, dst, ((y + pad) * w + pad) * ch, Width * ch);
        return new Raster(w, h, ch, dst);
    }

    /// <summary>np.rot90: k = 1 counter-clockwise, -1 clockwise, 2 half a turn.</summary>
    public Raster Rot90(int k)
    {
        var ch = Channels;
        if (k == 2)
        {
            var d2 = new byte[Data.Length];
            var n = Width * Height;
            for (var i = 0; i < n; i++)
                Buffer.BlockCopy(Data, i * ch, d2, (n - 1 - i) * ch, ch);
            return new Raster(Width, Height, ch, d2);
        }

        int nw = Height, nh = Width;
        var dst = new byte[Data.Length];
        for (var i = 0; i < nh; i++)
        for (var j = 0; j < nw; j++)
        {
            // result[i, j] = k == 1 ? m[j, W-1-i] : m[H-1-j, i]
            var sy = k == 1 ? j : Height - 1 - j;
            var sx = k == 1 ? Width - 1 - i : i;
            Buffer.BlockCopy(Data, (sy * Width + sx) * ch, dst, (i * nw + j) * ch, ch);
        }

        return new Raster(nw, nh, ch, dst);
    }

    /// <summary>
    /// Rotate so lines leaning by <paramref name="angleDegrees"/> run level. Canvas grown to fit, new area
    /// filled with the border colour (cv2.getRotationMatrix2D + warpAffine). Returns the image only: the
    /// engine reads from the straightened image, so no coordinates have to be mapped back.
    /// </summary>
    public Raster Deskew(double angleDegrees)
    {
        double rad = angleDegrees * Math.PI / 180, alpha = Math.Cos(rad), beta = Math.Sin(rad);
        double cx = Width / 2.0, cy = Height / 2.0;
        double m00 = alpha, m01 = beta, m02 = (1 - alpha) * cx - beta * cy;
        double m10 = -beta, m11 = alpha, m12 = beta * cx + (1 - alpha) * cy;
        var nw = (int)Math.Round(Height * Math.Abs(m01) + Width * Math.Abs(m00));
        var nh = (int)Math.Round(Height * Math.Abs(m00) + Width * Math.Abs(m01));
        m02 += nw / 2.0 - cx;
        m12 += nh / 2.0 - cy;

        // inverse of the 2x3 map: destination pixel -> source pixel
        var det = m00 * m11 - m01 * m10;
        double i00 = m11 / det, i01 = -m01 / det, i10 = -m10 / det, i11 = m00 / det;
        double i02 = -(i00 * m02 + i01 * m12), i12 = -(i10 * m02 + i11 * m12);

        var ch = Channels;
        var fill = EdgeMedian();
        var dst = new byte[nw * nh * ch];
        for (var y = 0; y < nh; y++)
        for (var x = 0; x < nw; x++)
        {
            var sx = i00 * x + i01 * y + i02;
            var sy = i10 * x + i11 * y + i12;
            var inside = sx >= 0 && sx <= Width - 1 && sy >= 0 && sy <= Height - 1;
            for (var c = 0; c < ch; c++)
                dst[(y * nw + x) * ch + c] = inside ? (byte)(Sample((float)sx, (float)sy, c) + 0.5f) : fill[c];
        }

        return new Raster(nw, nh, ch, dst);
    }

    private byte[] EdgeMedian()
    {
        var ch = Channels;
        var res = new byte[ch];
        var vals = new List<byte>(2 * (Width + Height));
        for (var c = 0; c < ch; c++)
        {
            vals.Clear();
            for (var x = 0; x < Width; x++)
            {
                vals.Add(Data[x * ch + c]);
                vals.Add(Data[((Height - 1) * Width + x) * ch + c]);
            }

            for (var y = 0; y < Height; y++)
            {
                vals.Add(Data[y * Width * ch + c]);
                vals.Add(Data[(y * Width + Width - 1) * ch + c]);
            }

            vals.Sort();
            res[c] = vals[vals.Count / 2];
        }

        return res;
    }

    /// <summary>Decode an upload. Alpha is flattened onto white, as a scan would be.</summary>
    public static Raster FromBitmap(SKBitmap bitmap)
    {
        using var rgba = bitmap.ColorType == SKColorType.Rgba8888 ? null : bitmap.Copy(SKColorType.Rgba8888);
        var source = rgba ?? bitmap;
        var premul = source.AlphaType != SKAlphaType.Unpremul;
        var src = source.GetPixelSpan();
        var rgb = new byte[bitmap.Width * bitmap.Height * 3];
        for (int i = 0, j = 0; j < rgb.Length; i += 4, j += 3)
        {
            int a = src[i + 3];
            for (var c = 0; c < 3; c++)
            {
                var v = premul ? src[i + c] : src[i + c] * a / 255; // premultiplied colour over white
                rgb[j + c] = (byte)Math.Min(255, v + (255 - a));
            }
        }

        return new Raster(bitmap.Width, bitmap.Height, 3, rgb);
    }

    /// <summary>
    /// JPEG data URL of a region, narrowed to <paramref name="maxWidth"/> if wider. This is what the
    /// user eyeballs next to a value, so it is a plain crop of the page, never the OCR text.
    /// </summary>
    public string ToJpegDataUrl(int x0, int y0, int x1, int y1, int maxWidth = 600, int quality = 80)
    {
        var crop = Crop(x0, y0, x1, y1);
        using var bmp = new SKBitmap(new SKImageInfo(crop.Width, crop.Height, SKColorType.Rgba8888, SKAlphaType.Opaque));
        var px = new byte[crop.Width * crop.Height * 4];
        for (int i = 0, j = 0; i < px.Length; i += 4, j += crop.Channels)
        {
            px[i] = crop.Data[j];
            px[i + 1] = crop.Channels == 3 ? crop.Data[j + 1] : crop.Data[j];
            px[i + 2] = crop.Channels == 3 ? crop.Data[j + 2] : crop.Data[j];
            px[i + 3] = 255;
        }

        System.Runtime.InteropServices.Marshal.Copy(px, 0, bmp.GetPixels(), px.Length);

        var image = SKImage.FromBitmap(bmp);
        if (crop.Width > maxWidth)
        {
            var info = new SKImageInfo(maxWidth, Math.Max(1, crop.Height * maxWidth / crop.Width), SKColorType.Rgba8888, SKAlphaType.Opaque);
            using var small = new SKBitmap(info);
            using (var pix = image.PeekPixels())
                pix.ScalePixels(small.PeekPixels(), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
            image.Dispose();
            image = SKImage.FromBitmap(small);
        }

        using (image)
        using (var data = image.Encode(SKEncodedImageFormat.Jpeg, quality))
            return "data:image/jpeg;base64," + Convert.ToBase64String(data.AsSpan());
    }
}
