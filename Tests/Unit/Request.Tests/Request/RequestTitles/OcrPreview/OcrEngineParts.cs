using System.Numerics;
using Request.Infrastructure.Ocr;

namespace Request.Tests.Request.RequestTitles.OcrPreview;

/// <summary>The managed pieces of the OCR port that stand in for OpenCV, plus the CTC decode, on synthetic data.</summary>
public class OcrEngineParts
{
    // ── CTC decode ────────────────────────────────────────────────────────────

    private static float[] Frames(int classes, params int[] ids)
    {
        var p = new float[ids.Length * classes];
        for (var t = 0; t < ids.Length; t++)
        {
            Array.Fill(p, 0.02f, t * classes, classes);
            p[t * classes + ids[t]] = 0.9f;
        }

        return p;
    }

    [Fact]
    public void Ctc_collapses_repeats_and_blanks_but_keeps_a_repeat_split_by_a_blank()
    {
        string[] chars = ["", "ก", "ข", " "];
        // ก ก _ ก ข ข _ _  ->  ก ก ข  (the blank between the two ก keeps both)
        var (text, confidence) = OcrEngine.Ctc(Frames(4, 1, 1, 0, 1, 2, 2, 0, 0), 0, 8, 4, chars);
        Assert.Equal("กกข", text);
        Assert.Equal(0.9f, confidence, 3);
    }

    [Fact]
    public void Ctc_reports_the_frames_of_each_kept_character()
    {
        var spans = new List<CharSpan>();
        // ก ก _ ก ข ข _ _  ->  ก [0,2)  ก [3,4)  ข [4,6)
        OcrEngine.Ctc(Frames(4, 1, 1, 0, 1, 2, 2, 0, 0), 0, 8, 4, ["", "ก", "ข", " "], spans);
        Assert.Equal([new CharSpan("ก", 0, 2), new CharSpan("ก", 3, 4), new CharSpan("ข", 4, 6)], spans);
    }

    [Fact]
    public void Ctc_does_not_stretch_a_span_over_frames_of_a_class_it_never_appended()
    {
        var spans = new List<CharSpan>();
        // class 4 is past the 4 known characters: it is dropped, and its repeat must not widen the ก before it
        var (text, _) = OcrEngine.Ctc(Frames(5, 1, 4, 4), 0, 3, 5, ["", "ก", "ข", " "], spans);
        Assert.Equal("ก", text);
        Assert.Equal([new CharSpan("ก", 0, 1)], spans);
    }

    [Fact]
    public void The_line_image_is_never_wider_than_the_recogniser_takes()
    {
        // 6000 x 60 colour crop: the model sees at most 3200 x 48, and span columns index that image
        var wide = OcrEngine.LineImage(new Raster(6000, 60, 3));
        Assert.Equal((3200, 48), (wide.Width, wide.Height));
        var narrow = OcrEngine.LineImage(new Raster(600, 60, 3));
        Assert.Equal((480, 48), (narrow.Width, narrow.Height));
    }

    [Fact]
    public void Ctc_of_only_blanks_is_empty_with_zero_confidence()
    {
        var (text, confidence) = OcrEngine.Ctc(Frames(4, 0, 0, 0), 0, 3, 4, ["", "ก", "ข", " "]);
        Assert.Equal("", text);
        Assert.Equal(0f, confidence);
    }

    [Fact]
    public void Ctc_reads_the_right_batch_row()
    {
        var both = Frames(4, 1, 0).Concat(Frames(4, 2, 0)).ToArray();
        Assert.Equal("ข", OcrEngine.Ctc(both, 2 * 4, 2, 4, ["", "ก", "ข", " "]).Text);
    }

    // ── Raster ────────────────────────────────────────────────────────────────

    private static Raster Grid(int w, int h) // pixel value = index, 1 channel
    {
        var d = new byte[w * h];
        for (var i = 0; i < d.Length; i++) d[i] = (byte)i;
        return new Raster(w, h, 1, d);
    }

    [Fact]
    public void Rot90_matches_numpy_rot90()
    {
        // [[0 1 2],[3 4 5]] -> counter-clockwise [[2 5],[1 4],[0 3]], clockwise [[3 0],[4 1],[5 2]]
        var g = Grid(3, 2);
        var ccw = g.Rot90(1);
        Assert.Equal((2, 3), (ccw.Width, ccw.Height));
        Assert.Equal(new byte[] { 2, 5, 1, 4, 0, 3 }, ccw.Data);
        Assert.Equal(new byte[] { 3, 0, 4, 1, 5, 2 }, g.Rot90(-1).Data);
        Assert.Equal(new byte[] { 5, 4, 3, 2, 1, 0 }, g.Rot90(2).Data);
    }

    [Fact]
    public void Resize_to_the_same_size_is_the_same_image()
    {
        var g = Grid(4, 4);
        Assert.Same(g, g.Resize(4, 4));
    }

    [Fact]
    public void Resize_is_bit_exact_with_opencv_4_linear()
    {
        // random 7x5 RGB image and the output of cv2.resize(img, (10, 4)) from OpenCV 4.10 (made-up pixels)
        byte[] input = [139, 74, 229, 241, 169, 65, 6, 160, 149, 106, 38, 175, 188, 205, 175, 229, 98, 249, 10, 148, 95, 86, 147, 198, 66, 39, 106, 213, 171, 45, 167, 57, 69, 81, 55, 14, 153, 178, 215, 76, 52, 39, 250, 72, 215, 50, 161, 223, 112, 172, 161, 233, 38, 17, 89, 1, 221, 6, 242, 127, 143, 6, 60, 210, 94, 25, 166, 33, 249, 189, 12, 204, 33, 57, 124, 30, 199, 149, 202, 119, 72, 220, 3, 209, 122, 136, 147, 77, 133, 82, 115, 87, 162, 230, 70, 71, 240, 62, 47, 184, 31, 34, 63, 65, 146];
        byte[] expected = [132, 83, 225, 180, 121, 140, 172, 155, 87, 41, 161, 133, 85, 83, 153, 135, 91, 159, 177, 182, 159, 208, 127, 222, 129, 120, 174, 18, 136, 88, 148, 119, 204, 99, 100, 174, 89, 106, 134, 169, 167, 92, 186, 92, 63, 154, 44, 64, 85, 43, 96, 94, 160, 159, 99, 127, 121, 101, 35, 47, 225, 86, 96, 169, 83, 175, 132, 79, 226, 158, 72, 190, 126, 58, 120, 88, 76, 116, 56, 127, 172, 109, 155, 113, 157, 92, 120, 191, 4, 153, 133, 131, 132, 108, 125, 116, 97, 110, 119, 122, 80, 164, 177, 71, 109, 208, 72, 71, 212, 77, 59, 193, 51, 44, 140, 49, 90, 83, 57, 154];
        var got = new Raster(7, 5, 3, input).Resize(10, 4);
        Assert.Equal(expected.Length, got.Data.Length);
        Assert.Equal(expected, got.Data);
    }

    [Fact]
    public void Crop_is_clamped_to_the_image_and_pad_adds_a_white_border()
    {
        var g = Grid(4, 4);
        var c = g.Crop(2, 2, 99, 99);
        Assert.Equal((2, 2), (c.Width, c.Height));
        Assert.Equal(new byte[] { 10, 11, 14, 15 }, c.Data);

        var p = new Raster(1, 1, 1, [7]).Pad(2);
        Assert.Equal(5, p.Width);
        Assert.Equal(7, p.Data[2 * 5 + 2]);
        Assert.Equal(255, p.Data[0]);
    }

    [Fact]
    public void Grey_uses_the_opencv_weights()
    {
        var rgb = new Raster(1, 1, 3, [255, 0, 0]).Gray;
        Assert.Equal(76, rgb.Data[0]); // 0.299 * 255
    }

    [Fact]
    public void Warp_matches_opencv_cubic_perspective_crop()
    {
        // random 8x6 RGB image, a slightly rotated rectangle, and cv2.warpPerspective(INTER_CUBIC,
        // BORDER_REPLICATE) of it from OpenCV 4.10 (made-up pixels)
        byte[] input = [78, 204, 64, 34, 16, 250, 233, 32, 103, 122, 13, 204, 138, 172, 208, 127, 124, 100, 12, 151, 222, 203, 251, 153, 211, 235, 80, 182, 176, 41, 88, 7, 141, 241, 73, 124, 223, 123, 222, 37, 84, 55, 200, 102, 211, 60, 159, 237, 53, 138, 57, 140, 55, 21, 7, 18, 118, 67, 241, 138, 148, 221, 56, 33, 89, 208, 34, 193, 76, 167, 197, 242, 177, 243, 188, 250, 92, 195, 51, 159, 144, 36, 75, 222, 86, 85, 118, 94, 59, 57, 79, 37, 219, 116, 234, 130, 213, 138, 152, 113, 99, 19, 176, 169, 19, 47, 154, 254, 119, 163, 122, 70, 255, 89, 16, 219, 40, 224, 81, 35, 126, 236, 5, 89, 126, 246, 188, 201, 215, 100, 100, 63, 81, 192, 156, 171, 194, 167, 128, 117, 191, 124, 43, 131];
        byte[] expected = [133, 93, 115, 154, 0, 137, 255, 78, 172, 159, 117, 180, 73, 83, 80, 119, 38, 28, 5, 55, 134, 87, 255, 121, 126, 183, 74, 27, 85, 187, 227, 94, 181, 51, 165, 138, 36, 70, 241, 96, 96, 101, 79, 127, 57];
        Vector2[] box = [new(1.3f, 0.7f), new(6.3f, 1.05f), new(6.1f, 4.65f), new(1.1f, 4.3f)];
        var crop = new Raster(8, 6, 3, input).WarpQuad(box, 5, 3);
        var mismatches = crop.Data.Zip(expected).Count(t => Math.Abs(t.First - t.Second) > 1);
        Assert.Equal(0, mismatches); // float32 corner coordinates may move a sample by 1/32 px: at most 1 level
    }

    [Fact]
    public void Warp_of_an_axis_aligned_integer_box_copies_the_pixels()
    {
        var g = Grid(8, 8);
        var crop = g.WarpQuad([new(2, 3), new(6, 3), new(6, 6), new(2, 6)], 4, 3);
        Assert.Equal(new byte[] { 26, 27, 28, 29, 34, 35, 36, 37, 42, 43, 44, 45 }, crop.Data);
    }

    [Fact]
    public void Deskew_grows_the_canvas_and_zero_degrees_keeps_it()
    {
        var img = new Raster(40, 20, 3, Enumerable.Repeat((byte)255, 40 * 20 * 3).ToArray());
        var same = img.Deskew(0);
        Assert.Equal((40, 20), (same.Width, same.Height));
        var turned = img.Deskew(10);
        Assert.True(turned.Width > 40 && turned.Height > 20);
    }

    [Fact]
    public void Jpeg_crop_is_a_data_url_no_wider_than_the_limit()
    {
        var img = new Raster(1000, 100, 3, Enumerable.Repeat((byte)200, 1000 * 100 * 3).ToArray());
        var url = img.ToJpegDataUrl(0, 0, 1000, 100, maxWidth: 600);
        Assert.StartsWith("data:image/jpeg;base64,", url);
        using var bmp = SkiaSharp.SKBitmap.Decode(Convert.FromBase64String(url["data:image/jpeg;base64,".Length..]));
        Assert.Equal(600, bmp.Width);
    }

    // ── Detector geometry ─────────────────────────────────────────────────────

    private static bool[] Bitmap(int w, int h, int x0, int y0, int x1, int y1)
    {
        var b = new bool[w * h];
        for (var y = y0; y <= y1; y++)
        for (var x = x0; x <= x1; x++)
            b[y * w + x] = true;
        return b;
    }

    [Fact]
    public void A_rectangle_blob_becomes_its_own_min_area_box()
    {
        var hulls = OcrGeometry.ComponentHulls(Bitmap(40, 20, 5, 4, 24, 11), 40, 20).ToList();
        var hull = Assert.Single(hulls);
        var (box, side) = OcrGeometry.MinAreaRect(hull);
        Assert.Equal(7f, side, 3); // pixel centres: 8 rows span 7
        var ordered = OcrGeometry.OrderPoints(box);
        Assert.Equal(new Vector2(5, 4), ordered[0]);
        Assert.Equal(new Vector2(24, 4), ordered[1]);
        Assert.Equal(new Vector2(24, 11), ordered[2]);
        Assert.Equal(new Vector2(5, 11), ordered[3]);
    }

    [Fact]
    public void Diagonally_touching_pixels_are_one_component_and_separate_blobs_are_two()
    {
        var w = 12;
        var diag = new bool[w * 4];
        diag[0 * w + 0] = diag[1 * w + 1] = diag[2 * w + 2] = true;
        Assert.Single(OcrGeometry.ComponentHulls(diag, w, 4));

        var two = Bitmap(30, 10, 1, 1, 5, 4);
        foreach (var (x, y) in new[] { (20, 2), (21, 2), (22, 3) }) two[y * 30 + x] = true;
        Assert.Equal(2, OcrGeometry.ComponentHulls(two, 30, 10).Count());
    }

    [Fact]
    public void A_tilted_blob_gets_a_tilted_box()
    {
        // a thin diagonal bar: its minimum-area rectangle is rotated, not axis aligned
        var w = 60;
        var b = new bool[w * 40];
        for (var i = 0; i < 40; i++)
        {
            b[(5 + i / 2) * w + 5 + i] = true;
            b[(6 + i / 2) * w + 5 + i] = true;
        }

        var (box, _) = OcrGeometry.MinAreaRect(OcrGeometry.ComponentHulls(b, w, 40).Single());
        Assert.True(box.Select(p => p.Y).Distinct().Count() > 2);
    }

    [Fact]
    public void Unclip_grows_by_area_ratio_over_perimeter_with_clipper_integer_rounding()
    {
        Vector2[] box = [new(10, 10), new(110, 10), new(110, 30), new(10, 30)]; // 100 x 20
        var (grown, side) = OcrGeometry.Unclip(box, 1.4f)!.Value;
        // d = 100 * 20 * 1.4 / 240 = 11.667; Clipper rounds each offset point to an integer:
        // 10 - 11.667 -> -2, 110 + 11.667 -> 122, 30 + 11.667 -> 42
        Assert.Equal(new Vector2(-2, -2), grown[0]);
        Assert.Equal(new Vector2(122, 42), grown[2]);
        Assert.Equal(44f, side, 3);
    }

    [Fact]
    public void Unclip_of_a_degenerate_box_is_null()
    {
        Assert.Null(OcrGeometry.Unclip([new(5, 5), new(5, 5), new(5, 5), new(5, 5)], 1.4f));
    }

    [Fact]
    public void Box_score_is_the_mean_probability_inside_the_box()
    {
        var w = 20;
        var prob = new float[w * 10];
        for (var y = 2; y <= 7; y++)
        for (var x = 4; x <= 15; x++)
            prob[y * w + x] = 0.8f;
        Vector2[] inside = [new(4, 2), new(15, 2), new(15, 7), new(4, 7)];
        Assert.Equal(0.8f, OcrGeometry.BoxScore(prob, w, 10, inside), 3);
        Vector2[] wider = [new(0, 0), new(19, 0), new(19, 9), new(0, 9)];
        Assert.True(OcrGeometry.BoxScore(prob, w, 10, wider) < 0.5f);
    }

    // ── Reading order ─────────────────────────────────────────────────────────

    private static Vector2[] Box(float x, float y, float w = 100, float h = 20) =>
        [new(x, y), new(x + w, y), new(x + w, y + h), new(x, y + h)];

    [Fact]
    public void Lines_are_ordered_in_rows_top_to_bottom_and_left_to_right()
    {
        // listed out of order; two rows of two, the second row's left box slightly higher
        var boxes = new[] { Box(300, 105), Box(20, 100), Box(300, 20), Box(20, 25) };
        var rows = ReadingOrder.Order(boxes);
        Assert.Equal(2, rows.Count);
        Assert.Equal(new[] { 3, 2 }, rows[0]);
        Assert.Equal(new[] { 1, 0 }, rows[1]);
    }

    [Fact]
    public void A_slightly_skewed_page_still_reads_as_rows()
    {
        // every line leans 1 degree: the right box of a row sits 5 px lower than the left one
        var boxes = new[] { Box(20, 20), Box(1000, 25), Box(20, 80), Box(1000, 85) };
        var rows = ReadingOrder.Order(boxes);
        Assert.Equal(new[] { 0, 1 }, rows[0]);
        Assert.Equal(new[] { 2, 3 }, rows[1]);
    }

    [Fact]
    public void Page_skew_is_the_median_line_angle()
    {
        Vector2[] Tilted(float y) => [new(0, y), new(1000, y + 17.45f), new(1000, y + 37.45f), new(0, y + 20)]; // ~1 degree
        var skew = ReadingOrder.PageSkew([Tilted(0), Tilted(100), Tilted(200)]);
        Assert.Equal(1.0, skew, 1);
        Assert.Equal(0, ReadingOrder.PageSkew([]));
    }

    // ── Thai text ─────────────────────────────────────────────────────────────

    [Fact]
    public void Canonical_composes_sara_am_and_orders_marks()
    {
        Assert.Equal("น้ำ", ThaiText.Canonical("นํ้า")); // nikhahit + tone + aa
        Assert.Equal("น้ำ", ThaiText.Canonical("น้ํา"));
        Assert.Equal("กิ้", ThaiText.Canonical("ก้ิ")); // vowel mark before tone mark
        Assert.Equal("ก", ThaiText.Canonical("ก​")); // zero-width space dropped
        Assert.Equal("ก ข", ThaiText.Canonical("  ก \t ข  "));
        Assert.Equal("แ", ThaiText.Canonical("เเ"));
        Assert.Equal("ฐ", ThaiText.Canonical("")); // legacy private-use glyph
    }

    [Fact]
    public void Script_fixups_only_touch_patterns_real_text_never_has()
    {
        Assert.Equal("พ.ศ. 2567", ThaiText.FixScripts("W.ศ. 2567"));
        Assert.Equal("๗๐.๘๒", ThaiText.FixScripts("๗o.๘๒"));
        Assert.Equal("Wi-Fi 1234", ThaiText.FixScripts("Wi-Fi 1234")); // Latin text untouched
    }

    [Fact]
    public void Invalid_share_flags_marks_with_no_consonant_under_them()
    {
        Assert.Equal(0, ThaiText.InvalidShare("สวัสดี"));
        Assert.True(ThaiText.InvalidShare("ูี้ซ์ ริ ร้ร้ ไ้") > 0.05);
        Assert.Equal(0, ThaiText.InvalidShare("abc"));
    }

    // ── Engine ────────────────────────────────────────────────────────────────

    [Fact]
    public void Blank_page_reads_as_no_text_and_exercises_both_models()
    {
        // Loads det.onnx and rec.onnx through ONNX Runtime on this machine, so a missing native
        // library or model file fails here rather than on the first upload.
        using var engine = new OcrEngine();
        var white = new Raster(600, 400, 3, Enumerable.Repeat((byte)255, 600 * 400 * 3).ToArray());
        var page = engine.ReadPage(white);
        Assert.Empty(page.Lines);
        Assert.Equal("", page.Text);

        var (text, _) = engine.RecognizeLine(new Raster(200, 40, 3, Enumerable.Repeat((byte)255, 200 * 40 * 3).ToArray()));
        Assert.Equal("", text.Trim());
    }
}
