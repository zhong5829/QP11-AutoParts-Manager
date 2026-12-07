using RapidOcrNet;
using SkiaSharp;

namespace QP11.Services.Vin;

/// <summary>
/// 本地车架号 OCR 引擎（RapidOcrNet/ONNX）。
/// 管线 = PP-OCRv5 mobile ONNX（det DBNet 任意角度四点多边形 → 透视矫正 → cls 0/180 分类 → rec CRNN），
/// 一次推理覆盖水平/斜排/倒拍；竖拍（字符横躺 90°）由整图 90° 旋转重试兜底。
/// 引擎懒加载单例 + lock 串行（RapidOcr 线程安全未承诺）；模型文件在 程序目录/models/v5/。
/// </summary>
public static class LocalVinOcrEngine
{
    private static readonly object _lock = new();
    private static RapidOcr? _ocr;

    private static string ModelDir => Path.Combine(AppContext.BaseDirectory, "models", "v5");

    /// <summary>是否已初始化（供 UI 提示首次识别耗时长于后续）。</summary>
    public static bool IsEngineReady => _ocr != null;

    private static RapidOcr GetOcr()
    {
        if (_ocr != null) return _ocr;
        lock (_lock)
        {
            if (_ocr != null) return _ocr;
            var dir = ModelDir;
            var ocr = new RapidOcr();
            ocr.InitModels(
                Path.Combine(dir, "ch_PP-OCRv5_mobile_det.onnx"),
                Path.Combine(dir, "ch_PP-LCNet_x0_25_textline_ori_cls_mobile.onnx"),
                Path.Combine(dir, "ch_PP-OCRv5_rec_mobile.onnx"),
                Path.Combine(dir, "ppocrv5_dict.txt"));
            _ocr = ocr;
            return ocr;
        }
    }

    /// <summary>
    /// 本地识别图片中的车架号：RapidOcr 全角度管线 → VinValidator 提取（含 O/I/Q 纠正）。
    /// 兜底顺序：原图 → Otsu 二值化（黑底白字铭牌）→ 90°CW/CCW 旋转 × {原图, Otsu}（竖拍字符横躺场景）。
    /// 返回（是否成功, VIN, OCR 原文, 失败原因/耗时说明）。
    /// </summary>
    public static (bool Success, string? Vin, string RawText, string Error) Recognize(byte[] imageBytes)
    {
        try
        {
            lock (_lock)
            {
                using var src = SKBitmap.Decode(imageBytes);
                if (src == null || src.Width == 0 || src.Height == 0)
                    return (false, null, "", "图片解码失败");

                var sw = System.Diagnostics.Stopwatch.StartNew();
                var allText = new List<string>();

                // ① 原图整跑（水平/斜排/倒拍一次命中——det 多边形 + 透视矫正 + cls 全自动）
                var r = RunCore(src);
                allText.Add(r);
                if (VinValidator.TryExtractVin(r, out var v))
                    return Hit(sw, v, allText, "0°");

                // ② Otsu 二值化（黑底白字铭牌：白字转黑字后 rec 字符不粘连）
                using (var otsu = OtsuBinarize(src))
                {
                    r = RunCore(otsu);
                    allText.Add(r);
                    if (VinValidator.TryExtractVin(r, out v))
                        return Hit(sw, v, allText, "0° 二值化");
                }

                // ③ 竖拍兜底：90° 步进旋转 × {原图, Otsu}（旋转后字符转正，管线正常读）
                foreach (var (name, cw) in new[] { ("90°CW", true), ("90°CCW", false) })
                {
                    using var rotated = Rotate90(src, cw);
                    r = RunCore(rotated);
                    allText.Add(r);
                    if (VinValidator.TryExtractVin(r, out v))
                        return Hit(sw, v, allText, name);

                    using var otsu = OtsuBinarize(rotated);
                    r = RunCore(otsu);
                    allText.Add(r);
                    if (VinValidator.TryExtractVin(r, out v))
                        return Hit(sw, v, allText, name + " 二值化");
                }

                sw.Stop();
                return (false, null, string.Join("\n", allText),
                    $"本地 OCR 未提取到有效车架号（{sw.ElapsedMilliseconds}ms）");
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "[VinOcr] 识别异常");
            return (false, null, "", $"本地 OCR 异常：{ex.Message}");
        }
    }

    private static (bool Success, string? Vin, string RawText, string Error) Hit(
        System.Diagnostics.Stopwatch sw, string vin, List<string> allText, string tag)
    {
        sw.Stop();
        Serilog.Log.Information("[VinOcr] hit {Tag} vin={Vin} cost={Ms}ms", tag, vin, sw.ElapsedMilliseconds);
        return (true, vin, string.Join("\n", allText), $"本地OCR {sw.ElapsedMilliseconds}ms（{tag}）");
    }

    /// <summary>RapidOcr 单次识别（TextBlocks 按位置序拼接）。</summary>
    private static string RunCore(SKBitmap bmp)
    {
        OcrResult result;
        try
        {
            result = GetOcr().Detect(bmp, RapidOcrOptions.Default);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"OCR 模型初始化失败（models/v5/）: {ex.Message}", ex);
        }
        return result.TextBlocks == null ? "" : string.Join("\n", result.TextBlocks.Select(b => b.Text));
    }

    /// <summary>90° 旋转（SkiaSharp canvas，白底填充）。</summary>
    private static SKBitmap Rotate90(SKBitmap src, bool clockwise)
    {
        var dst = new SKBitmap(src.Height, src.Width, SKColorType.Bgra8888, SKAlphaType.Opaque);
        dst.Erase(SKColors.White);
        using var canvas = new SKCanvas(dst);
        using var paint = new SKPaint { IsAntialias = true };
        if (clockwise)
        {
            canvas.Translate(src.Height, 0);
            canvas.RotateDegrees(90);
        }
        else
        {
            canvas.Translate(0, src.Width);
            canvas.RotateDegrees(-90);
        }
        canvas.DrawBitmap(src, 0, 0, paint);
        return dst;
    }

    /// <summary>灰度直方图 Otsu 全局阈值二值化（输出白底黑字）。手写实现（无 OpenCV 依赖）。</summary>
    private static SKBitmap OtsuBinarize(SKBitmap src)
    {
        using var unified = src.Copy(SKColorType.Bgra8888);
        var px = unified.PeekPixels() ?? throw new InvalidOperationException("OCR 预处理失败");
        var span = px.GetPixelSpan<byte>();
        int w = unified.Width, h = unified.Height, stride = unified.RowBytes;

        // 灰度直方图
        var hist = new int[256];
        for (int y = 0; y < h; y++)
        {
            var row = span.Slice(y * stride, w * 4);
            for (int x = 0; x < w; x++)
            {
                int i = x * 4;
                hist[(row[i] * 299 + row[i + 1] * 587 + row[i + 2] * 114) / 1000]++;
            }
        }

        // Otsu：最大化类间方差
        long total = (long)w * h, sumAll = 0;
        for (int i = 0; i < 256; i++) sumAll += (long)i * hist[i];
        long wB = 0, sumB = 0;
        double maxVar = -1;
        int threshold = 128;
        for (int t = 0; t < 256; t++)
        {
            wB += hist[t];
            if (wB == 0) continue;
            var wF = total - wB;
            if (wF == 0) break;
            sumB += (long)t * hist[t];
            var mB = (double)sumB / wB;
            var mF = (double)(sumAll - sumB) / wF;
            var between = (double)wB * wF * (mB - mF) * (mB - mF);
            if (between > maxVar) { maxVar = between; threshold = t; }
        }

        var dst = new SKBitmap(w, h, SKColorType.Bgra8888, SKAlphaType.Opaque);
        var dpx = dst.PeekPixels() ?? throw new InvalidOperationException("OCR 预处理失败");
        var dspan = dpx.GetPixelSpan<byte>();
        int dstride = dst.RowBytes;
        for (int y = 0; y < h; y++)
        {
            var srow = span.Slice(y * stride, w * 4);
            var drow = dspan.Slice(y * dstride, w * 4);
            for (int x = 0; x < w; x++)
            {
                int i = x * 4;
                byte g = (byte)((srow[i] * 299 + srow[i + 1] * 587 + srow[i + 2] * 114) / 1000);
                byte v = g < threshold ? (byte)0 : (byte)255;
                drow[i] = drow[i + 1] = drow[i + 2] = v;
                drow[i + 3] = 255;
            }
        }
        return dst;
    }
}
