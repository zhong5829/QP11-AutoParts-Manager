using System.Security.Cryptography;

namespace QP11.WebApi.Services;

/// <summary>短链记录：短码对应的详情页参数。</summary>
public sealed record ShortLinkRecord(string Vin, long Exp, string Keyword, long CreatedAt);

/// <summary>
/// 配件详情页短链服务：短码 → (vin, exp, keyword)。
/// JSON 落盘 + 内存缓存，重启不丢；同参数复用同码；过期记录惰性清理。
/// 短码本身即访问凭证（随机不可枚举），安全性等价于原 HMAC 签名长链接。
/// </summary>
public sealed class ShortLinkService
{
    private const int CodeLength = 6;
    private const string CodeAlphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";

    private readonly object _lock = new();
    private readonly string _path;
    private Dictionary<string, ShortLinkRecord> _links = new(StringComparer.Ordinal);

    public ShortLinkService()
    {
        _path = Path.Combine(AppContext.BaseDirectory, "shortlinks.json");
        Load();
    }

    /// <summary>创建短码；同 (vin, exp, keyword) 已存在时复用同码。</summary>
    public string Create(string vin, long expUnix, string keyword)
    {
        lock (_lock)
        {
            Cleanup();
            foreach (var (existing, rec) in _links)
            {
                if (rec.Vin == vin && rec.Exp == expUnix && rec.Keyword == keyword)
                    return existing;
            }

            string code = GenerateCode();
            _links[code] = new ShortLinkRecord(vin, expUnix, keyword,
                DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            Save();
            return code;
        }
    }

    /// <summary>解析短码；不存在或已过期返回 null（过期记录顺手清理）。</summary>
    public ShortLinkRecord? Resolve(string code)
    {
        lock (_lock)
        {
            if (!_links.TryGetValue(code, out var rec))
                return null;
            if (DateTimeOffset.UtcNow.ToUnixTimeSeconds() > rec.Exp)
            {
                _links.Remove(code);
                Save();
                return null;
            }
            return rec;
        }
    }

    private void Cleanup()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var expired = _links.Where(kv => kv.Value.Exp <= now).Select(kv => kv.Key).ToList();
        if (expired.Count == 0) return;
        foreach (var code in expired) _links.Remove(code);
        Save();
    }

    private static string GenerateCode()
    {
        var bytes = RandomNumberGenerator.GetBytes(CodeLength);
        return new string(bytes.Select(b => CodeAlphabet[b % CodeAlphabet.Length]).ToArray());
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_path)) return;
            var json = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, ShortLinkRecord>>(
                File.ReadAllText(_path));
            if (json != null)
                _links = new Dictionary<string, ShortLinkRecord>(json, StringComparer.Ordinal);
        }
        catch
        {
            // 损坏时从空表开始，不影响主业务
        }
    }

    private void Save()
    {
        try
        {
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, System.Text.Json.JsonSerializer.Serialize(_links));
            File.Move(tmp, _path, overwrite: true);
        }
        catch
        {
            // 落盘失败仅影响重启后短码丢失，不中断请求
        }
    }
}
