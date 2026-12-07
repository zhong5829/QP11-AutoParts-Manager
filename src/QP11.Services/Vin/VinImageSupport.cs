using System.Text.RegularExpressions;

namespace QP11.Services.Vin;

/// <summary>VIN 图片输入校验（静态纯函数）。</summary>
public static class VinImageSupport
{
    private static readonly string[] AllowedMime = ["image/png", "image/jpeg", "image/webp", "image/gif"];
    public const long MaxImageBytes = 10 * 1024 * 1024;   // 10MB

    /// <summary>校验图片字节与格式，返回错误描述；null 表示通过。</summary>
    public static string? ValidateImage(byte[]? imageBytes, string mimeType)
    {
        if (imageBytes is null || imageBytes.Length == 0) return "图片内容为空";
        if (imageBytes.Length > MaxImageBytes) return $"图片超过大小限制（{MaxImageBytes / 1024 / 1024}MB）";
        if (!AllowedMime.Contains(mimeType)) return $"不支持的图片格式：{mimeType}（支持 png/jpeg/webp/gif）";
        return null;
    }
}

/// <summary>VIN 格式校验/文本提取（静态纯函数）。</summary>
public static class VinValidator
{
    // 严格：17 位，排除易混淆字母 I/O/Q（GB 16735）；边界用前瞻后顾断言（中文相邻时 \b 会失配）
    private static readonly Regex VinPattern =
        new(@"(?<![A-Z0-9])[A-HJ-NPR-Z0-9]{17}(?![A-Z0-9])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // 宽松：允许 O/I/Q 混入（印刷体误识），纠正后须 IsValidVin 校验
    private static readonly Regex VinPatternLoose =
        new(@"(?<![A-Z0-9])[A-Z0-9]{17}(?![A-Z0-9])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static bool IsValidVin(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        return text.Trim().Length == 17 && VinPattern.IsMatch(text.Trim());
    }

    /// <summary>从 OCR 文本中提取车架号：宽松抓候选 → O/Q→0、I→1 纠正 → 严格校验，多候选取首个。</summary>
    public static bool TryExtractVin(string? text, out string vin)
    {
        vin = "";
        if (string.IsNullOrWhiteSpace(text)) return false;

        var candidates = new List<string>();
        foreach (Match m in VinPattern.Matches(text))
            candidates.Add(NormalizeCandidate(m.Value));
        foreach (Match m in VinPatternLoose.Matches(text))
        {
            var normalized = NormalizeCandidate(m.Value);
            if (IsValidVin(normalized)) candidates.Add(normalized);
        }

        vin = candidates.Select(NormalizeCandidate)
            .Where(IsValidVin)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault() ?? "";
        return vin.Length > 0;
    }

    // O/Q→0、I→1（VIN 码位不含这三个字母；仅当纠正后整体合法才采用）
    private static string NormalizeCandidate(string candidate) => candidate
        .Replace('O', '0').Replace('Q', '0').Replace('I', '1');
}
