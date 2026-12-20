using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using QP11.Core.Entities;
using QP11.Core.Interfaces;
using Serilog;

namespace QP11.Services;

/// <summary>
/// 宜配网（跑街令 App / pjlapi.paojd.cn）VIN 配件数据源。
/// 配件口径：中国品牌（type=super）+ 配件筛选三大分类（传动系统 / 转向系统 / 前后桥）下所有小分类的商品。
/// 登录：手机号+短信验证码（发短信前需过顶象滑块）或账号密码；登录后用 unitag 反复换 token 续期。
/// 响应 data 在 encry=1 时为自定义加密（base64 → 4 字节分组 XOR → base64 → UTF-8 JSON）。
/// </summary>
public class YipartsDataSource : IVinDataSource
{
    /// <summary>数据源名称（界面显示与登录项匹配均用此名）</summary>
    public const string YipartsSourceName = "宜配网";

    private readonly HttpClient _httpClient;
    private readonly IConfiguration _config;

    private string? _token;
    private string? _devcode;
    private string? _unitag;
    private long _etime;           // token 到期时间（Unix 秒）
    private string? _savedPhone;

    private DateTime _tokenFileLastWrite = DateTime.MinValue;

    private static readonly string TokenFilePath = Path.Combine(
        AppDomain.CurrentDomain.BaseDirectory, "Data", "vin_token_yiparts.json");

    // decodeVin → GetPartCards 上下文（mod3_id / vin_year 仅解码返回，配件查询需要）
    private string? _lastVin;
    private string? _lastMod3Id;
    private string? _lastVinYear;

    /// <summary>配件筛选：仅取这三个大分类下的所有小分类</summary>
    private static readonly string[] FilterTopCategories = ["传动系统", "转向系统", "前后桥"];

    private const string AppVersion = "8.2.2";
    private const string Client = "uniapp";
    private const string From = "PJLAND";
    private const string DefaultApiBase = "https://pjlapi.paojd.cn";

    /// <summary>最近一次失败原因（供界面提示）</summary>
    public string? LastError { get; private set; }

    /// <summary>配件结果缓存（按 mod3Id|vinYear，10分钟内同车型不重复请求 20+ 个品牌接口）</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime Expire, VinPartPageResult Result)> _partsCache = new();
    private static readonly TimeSpan PartsCacheDuration = TimeSpan.FromMinutes(10);

    public string SourceName => YipartsSourceName;

    private string ApiBase => (_config["Yiparts:ApiBaseUrl"] ?? DefaultApiBase).TrimEnd('/');

    public event EventHandler? LoginStatusChanged;

    public YipartsDataSource(HttpClient httpClient, IConfiguration config)
    {
        _httpClient = httpClient;
        _config = config;
        LoadTokenFromFile();
    }

    public bool IsLoggedIn
    {
        get
        {
            ReloadTokenIfChanged();
            // token 过期但 unitag 还在：视为已登录，具体请求前会自动 buildToken 续期
            return IsTokenValid() || !string.IsNullOrEmpty(_unitag);
        }
    }

    public DateTime? GetTokenExpiryTime()
        => _etime > 0 ? DateTimeOffset.FromUnixTimeSeconds(_etime).LocalDateTime : null;

    #region Token 持久化

    private void LoadTokenFromFile()
    {
        try
        {
            if (!File.Exists(TokenFilePath)) return;
            var json = File.ReadAllText(TokenFilePath);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            _token = root.TryGetProperty("token", out var tk) ? tk.GetString() : null;
            _devcode = root.TryGetProperty("devcode", out var dc) ? dc.GetString() : null;
            _unitag = root.TryGetProperty("unitag", out var ut) ? ut.GetString() : null;
            _etime = root.TryGetProperty("etime", out var et) && et.ValueKind == JsonValueKind.Number ? et.GetInt64() : 0;
            _savedPhone = root.TryGetProperty("phone", out var ph) ? ph.GetString() : null;
            _tokenFileLastWrite = File.GetLastWriteTimeUtc(TokenFilePath);
        }
        catch { /* 加载失败不影响启动 */ }
    }

    private void SaveTokenToFile()
    {
        try
        {
            var dir = Path.GetDirectoryName(TokenFilePath)!;
            Directory.CreateDirectory(dir);
            var json = JsonSerializer.Serialize(new
            {
                token = _token,
                devcode = _devcode,
                unitag = _unitag,
                etime = _etime,
                phone = _savedPhone
            });
            File.WriteAllText(TokenFilePath, json);
            _tokenFileLastWrite = File.GetLastWriteTimeUtc(TokenFilePath);
        }
        catch { /* 保存失败不影响主流程 */ }
    }

    private void ReloadTokenIfChanged()
    {
        try
        {
            if (!File.Exists(TokenFilePath)) return;
            var lastWrite = File.GetLastWriteTimeUtc(TokenFilePath);
            if (lastWrite == _tokenFileLastWrite) return;
            LoadTokenFromFile();
        }
        catch { /* 文件可能正被写入，忽略本次 */ }
    }

    private bool IsTokenValid()
        => !string.IsNullOrEmpty(_token) && DateTimeOffset.UtcNow.ToUnixTimeSeconds() < _etime - 30;

    private async Task<bool> EnsureTokenAsync(CancellationToken ct)
    {
        ReloadTokenIfChanged();
        if (IsTokenValid()) return true;
        if (!string.IsNullOrEmpty(_unitag))
            return await RefreshTokenAsync(ct);
        return false;
    }

    private void MarkLoggedOut()
    {
        _token = null;
        _devcode = null;
        _unitag = null;
        _etime = 0;
        SaveTokenToFile();
        LoginStatusChanged?.Invoke(this, EventArgs.Empty);
    }

    #endregion

    #region 加解密

    private static readonly uint[] Gd =
    [
        3121344, 5346, 32, 5768, 345, 3434, 4563, 895345, 45345, 8945345, 453345,
        4895345, 34535, 8945, 389354, 3489535, 34543445
    ];

    /// <summary>由 token 计算解密密钥字符串：MD5(token) 十六进制取数字、去前导0、取前7位（不足补0）</summary>
    private static string ComputeKeyString(string token)
    {
        var md5 = MD5.HashData(Encoding.UTF8.GetBytes(token));
        var hex = Convert.ToHexString(md5).ToLowerInvariant();
        var digits = new string(hex.Where(char.IsDigit).ToArray()).TrimStart('0');
        if (digits.Length >= 7) return digits[..7];
        if (digits.Length > 0) return digits.PadRight(7, '0');
        return "1000000";
    }

    /// <summary>解密接口返回 data（对应 App 的 Hd 函数）：base64 → 4字节分组 XOR（密钥流）→ base64 → UTF-8</summary>
    internal static string DecryptData(string enc, string? token)
    {
        uint key = 0;
        if (!string.IsNullOrEmpty(token) && uint.TryParse(ComputeKeyString(token), out var k))
            key = k;
        if (key == 0) key = 3090712;

        var s = enc.Replace(' ', '+');
        var bytes = Convert.FromBase64String(s);
        var outBytes = new byte[bytes.Length];
        for (int i = 0; i < bytes.Length; i += 4)
        {
            uint kv = unchecked(key + Gd[i % Gd.Length]);
            outBytes[i] = (byte)(bytes[i] ^ (kv & 0xFF));
            if (i + 1 < bytes.Length) outBytes[i + 1] = (byte)(bytes[i + 1] ^ ((kv >> 8) & 0xFF));
            if (i + 2 < bytes.Length) outBytes[i + 2] = (byte)(bytes[i + 2] ^ ((kv >> 16) & 0xFF));
            if (i + 3 < bytes.Length) outBytes[i + 3] = (byte)(bytes[i + 3] ^ ((kv >> 24) & 0xFF));
        }
        var b64 = Encoding.ASCII.GetString(outBytes);
        var pad = (4 - b64.Length % 4) % 4;
        if (pad > 0) b64 += new string('=', pad);
        var inner = Convert.FromBase64String(b64);
        return Encoding.UTF8.GetString(inner);
    }

    #endregion

    #region HTTP 公共方法

    private readonly record struct PjlResult(bool Status, JsonElement? Data, string? Error, string? Code)
    {
        public bool AuthExpired =>
            !Status && (Code == "noLogin"
                || (Error ?? "").Contains("token异常")
                || (Error ?? "").Contains("登录已过期")
                || (Error ?? "").Contains("unitag无效")
                || (Error ?? "").Contains("unitag已过期")
                || (Error ?? "").Contains("重新登录"));
    }

    private static string GetStr(JsonElement el, string name)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(name, out var v)) return "";
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString() ?? "",
            JsonValueKind.Number => v.ToString(),
            _ => ""
        };
    }

    private string BuildGetUrl(string path, Dictionary<string, string?>? query)
    {
        var parts = new List<string>();
        if (query != null)
            foreach (var kv in query)
                parts.Add($"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value ?? "")}");
        parts.Add("token=" + Uri.EscapeDataString(_token ?? ""));
        parts.Add("from=" + From);
        parts.Add("devcode=" + Uri.EscapeDataString(_devcode ?? ""));
        parts.Add("version=" + AppVersion);
        parts.Add("client=" + Client);
        return $"{ApiBase}{path}?{string.Join("&", parts)}";
    }

    private async Task<PjlResult> GetOnceAsync(string path, Dictionary<string, string?>? query, CancellationToken ct)
    {
        var url = BuildGetUrl(path, query);
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", "okhttp/3.12.11");
        var resp = await _httpClient.SendAsync(req, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        return ParseEnvelope(text);
    }

    private async Task<PjlResult> GetAsync(string path, Dictionary<string, string?>? query, CancellationToken ct)
    {
        var res = await GetOnceAsync(path, query, ct);
        if (res.AuthExpired && !string.IsNullOrEmpty(_unitag) && await RefreshTokenAsync(ct))
            res = await GetOnceAsync(path, query, ct);
        if (res.AuthExpired) MarkLoggedOut();
        return res;
    }

    private async Task<PjlResult> PostOnceAsync(string path, Dictionary<string, object?> data, CancellationToken ct, bool includeAuth)
    {
        var payload = new Dictionary<string, object?>(data)
        {
            ["token"] = includeAuth ? (_token ?? "") : "",
            ["from"] = From,
            ["devcode"] = includeAuth ? (_devcode ?? "") : "",
            ["version"] = AppVersion,
            ["client"] = Client
        };
        var json = JsonSerializer.Serialize(payload);
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{ApiBase}{path}")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        req.Headers.TryAddWithoutValidation("User-Agent", "okhttp/3.12.11");
        var resp = await _httpClient.SendAsync(req, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        return ParseEnvelope(text);
    }

    private PjlResult ParseEnvelope(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            var status = root.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.True;
            var code = GetStr(root, "code");
            var encry = root.TryGetProperty("encry", out var en) && en.ValueKind == JsonValueKind.Number ? en.GetInt32() : 0;

            if (status)
            {
                if (!root.TryGetProperty("data", out var dataEl) || dataEl.ValueKind == JsonValueKind.Null)
                    return new PjlResult(true, null, null, code);
                if (encry == 1 && dataEl.ValueKind == JsonValueKind.String)
                {
                    var dec = DecryptData(dataEl.GetString() ?? "", _token);
                    using var inner = JsonDocument.Parse(dec);
                    return new PjlResult(true, inner.RootElement.Clone(), null, code);
                }
                return new PjlResult(true, dataEl.Clone(), null, code);
            }

            var msg = root.TryGetProperty("data", out var de) && de.ValueKind == JsonValueKind.String
                ? de.GetString() ?? ""
                : (root.TryGetProperty("msg", out var me) && me.ValueKind == JsonValueKind.String ? me.GetString() ?? "" : "");
            if (string.IsNullOrEmpty(msg)) msg = code;
            return new PjlResult(false, null, msg, code);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "宜配网响应解析失败: {Text}", text.Length > 200 ? text[..200] : text);
            return new PjlResult(false, null, "响应格式异常", null);
        }
    }

    private void ApplyTokenData(JsonElement d)
    {
        _token = GetStr(d, "token");
        _devcode = GetStr(d, "devcode");
        if (d.TryGetProperty("etime", out var et))
        {
            if (et.ValueKind == JsonValueKind.Number && et.TryGetInt64(out var n)) _etime = n;
            else if (et.ValueKind == JsonValueKind.String && long.TryParse(et.GetString(), out var s)) _etime = s;
        }
        SaveTokenToFile();
    }

    #endregion

    #region IVinDataSource 实现

    public async Task<bool> RefreshTokenAsync(CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(_unitag))
        {
            MarkLoggedOut();
            return false;
        }
        try
        {
            var res = await PostOnceAsync("/base/buildToken",
                new Dictionary<string, object?> { ["unitag"] = _unitag }, ct, includeAuth: false);
            if (res.Status && res.Data is { ValueKind: JsonValueKind.Object } d)
            {
                ApplyTokenData(d);
                return IsTokenValid();
            }
            if (res.AuthExpired || (res.Error ?? "").Contains("unitag"))
                MarkLoggedOut();
            LastError = res.Error ?? "宜配网刷新Token失败";
            return false;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "宜配网刷新Token异常");
            LastError = "宜配网刷新Token异常";
            return false;
        }
    }

    public async Task StartupRefreshAsync()
    {
        try
        {
            ReloadTokenIfChanged();
            if (string.IsNullOrEmpty(_unitag) || IsTokenValid()) return;
            await RefreshTokenAsync();
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "宜配网启动续期异常，忽略");
        }
    }

    public async Task<bool> SendSmsAsync(string phone, CancellationToken ct = default, string? captcha = null)
    {
        try
        {
            LastError = null;
            var res = await PostOnceAsync("/data/sendMobilecode", new Dictionary<string, object?>
            {
                ["act"] = "login",
                ["mobile"] = phone,
                ["captcha"] = captcha ?? ""
            }, ct, includeAuth: false);
            if (!res.Status)
            {
                LastError = res.Error ?? "发送验证码失败";
                Log.Warning("宜配网发送短信失败: {Err}", LastError);
                return false;
            }
            _savedPhone = phone;
            SaveTokenToFile();
            return true;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "宜配网发送短信异常");
            LastError = "发送验证码异常";
            return false;
        }
    }

    public async Task<bool> LoginAsync(string phone, string smsCode, CancellationToken ct = default)
    {
        try
        {
            LastError = null;
            // 先校验验证码（跑街令 App 登录流程一致：checkMobileCode → base/login）
            var chk = await PostOnceAsync("/data/checkMobileCode", new Dictionary<string, object?>
            {
                ["mobile"] = phone,
                ["mobile_code"] = smsCode,
                ["act"] = "login"
            }, ct, includeAuth: false);
            if (!chk.Status)
            {
                LastError = chk.Error ?? "验证码校验失败";
                Log.Warning("宜配网校验验证码失败: {Err}", LastError);
                return false;
            }
            var login = await PostOnceAsync("/base/login", new Dictionary<string, object?>
            {
                ["type"] = "mobile",
                ["mobile"] = phone,
                ["mobile_code"] = smsCode
            }, ct, includeAuth: false);
            if (!login.Status || login.Data is not { ValueKind: JsonValueKind.Object } ld)
            {
                LastError = login.Error ?? "登录失败";
                return false;
            }
            if (ld.TryGetProperty("unitag", out var ut) && ut.ValueKind == JsonValueKind.String)
                _unitag = ut.GetString();
            if (ld.TryGetProperty("token", out var tk) && tk.ValueKind == JsonValueKind.Object)
                ApplyTokenData(tk);
            _savedPhone = phone;
            SaveTokenToFile();

            var ok = await RefreshTokenAsync(ct);
            if (!ok) return false;
            LastError = null;
            return true;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "宜配网登录异常");
            LastError = "登录异常";
            return false;
        }
    }

    /// <summary>账号密码登录（宜配通行证：账号=手机号，密码 8-20 位数字字母组合）</summary>
    public async Task<bool> LoginByPasswordAsync(string account, string password, CancellationToken ct = default)
    {
        try
        {
            LastError = null;
            var login = await PostOnceAsync("/base/login", new Dictionary<string, object?>
            {
                ["type"] = "password",
                ["username"] = account,
                ["password"] = password
            }, ct, includeAuth: false);
            if (!login.Status || login.Data is not { ValueKind: JsonValueKind.Object } ld)
            {
                LastError = login.Error ?? "账号或密码错误";
                return false;
            }
            if (ld.TryGetProperty("unitag", out var ut) && ut.ValueKind == JsonValueKind.String)
                _unitag = ut.GetString();
            if (ld.TryGetProperty("token", out var tk) && tk.ValueKind == JsonValueKind.Object)
                ApplyTokenData(tk);
            _savedPhone = account;
            SaveTokenToFile();

            var ok = await RefreshTokenAsync(ct);
            if (!ok) return false;
            LastError = null;
            return true;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "宜配网账号密码登录异常");
            LastError = "登录异常";
            return false;
        }
    }

    public async Task<VinDecodeResult?> DecodeVinAsync(string vin, CancellationToken ct = default)
    {
        LastError = null;
        _lastVin = null;
        _lastMod3Id = null;
        _lastVinYear = null;
        try
        {
            if (!await EnsureTokenAsync(ct))
            {
                LastError = "宜配网未登录";
                return null;
            }
            var res = await GetAsync("/data/decodeVin", new Dictionary<string, string?> { ["vin"] = vin }, ct);
            if (!res.Status || res.Data is not { ValueKind: JsonValueKind.Object } root)
            {
                LastError = res.Error ?? "宜配网VIN解码失败";
                return null;
            }

            var from = GetStr(root, "from");
            if (!string.Equals(from, "ypc", StringComparison.OrdinalIgnoreCase))
            {
                LastError = "宜配网未匹配到该车型";
                return null;
            }
            if (!root.TryGetProperty("model", out var models) || models.ValueKind != JsonValueKind.Array || models.GetArrayLength() == 0)
            {
                LastError = "宜配网未解码出车型";
                return null;
            }

            var m = models[0];
            var startYear = GetStr(m, "mod3_start_year");
            var endYear = GetStr(m, "mod3_end_year");
            var yearRange = startYear;
            if (!string.IsNullOrEmpty(endYear) && endYear != "-" && endYear != "0")
                yearRange = $"{startYear}-{endYear}";

            var mod3Id = GetStr(m, "mod3_id");
            var vinYear = GetStr(m, "vin_year");
            _lastVin = vin;
            _lastMod3Id = mod3Id;
            _lastVinYear = vinYear;

            var series = GetStr(m, "mod1_name");
            var mod2 = GetStr(m, "mod2_name");
            var mod3 = GetStr(m, "mod3_name");
            var modelsText = string.Join(" ", new[] { mod2, mod3 }.Where(s => !string.IsNullOrEmpty(s)));
            var brand = GetStr(m, "brand_name");
            if (string.IsNullOrEmpty(brand)) brand = GetStr(root, "brand_name");
            var ccName = GetStr(m, "mod3_cc_name");
            if (string.IsNullOrEmpty(ccName)) ccName = GetStr(m, "mod3_cc");

            return new VinDecodeResult
            {
                Vin = vin,
                Brand = brand,
                Manufacturers = GetStr(m, "make_name"),
                Series = series,
                Models = modelsText,
                ChassisCode4 = GetStr(m, "mod3_chassis"),
                DisplacementWithT = ccName,
                EngineModel = GetStr(m, "mod3_engine"),
                YearRange = yearRange,
                Generation = mod2,
                DriveModel = GetStr(m, "mod3_drive"),
                TransmissionDescription = GetStr(m, "mod3_transmission"),
                ProductTime = vinYear,
                // VehicleIds 存解码上下文：[0]=mod3Id，[1]=vin_year，供 GetPartCardsAsync 使用（避免并发查询共用 _last 字段）
                VehicleIds = string.IsNullOrEmpty(mod3Id) ? [] : [mod3Id, vinYear]
            };
        }
        catch (Exception ex)
        {
            Log.Error(ex, "宜配网VIN解码异常: {Vin}", vin);
            LastError = "宜配网VIN解码异常";
            return null;
        }
    }

    public async Task<VinPartPageResult?> GetPartCardsAsync(string vin, VinDecodeResult vehicleInfo, int page = 1, CancellationToken ct = default)
    {
        // 一次返回该 VIN 全部结果，后续页返回空
        if (page > 1) return new VinPartPageResult { Current = page, Pages = 1, Total = 0 };
        LastError = null;
        try
        {
            if (!await EnsureTokenAsync(ct))
            {
                LastError = "宜配网未登录";
                return null;
            }

            // 优先用调用方传入的车型解码结果（VehicleIds[0]=mod3Id, [1]=vin_year），支持并发查询
            var mod3Id = vehicleInfo?.VehicleIds.Count > 0 ? vehicleInfo.VehicleIds[0] : null;
            var vinYear = vehicleInfo?.VehicleIds.Count > 1 ? vehicleInfo.VehicleIds[1] : null;
            if (string.IsNullOrEmpty(mod3Id))
            {
                mod3Id = _lastMod3Id;
                vinYear = _lastVinYear;
            }
            if (string.IsNullOrEmpty(mod3Id))
            {
                if (!string.Equals(_lastVin, vin, StringComparison.OrdinalIgnoreCase))
                {
                    var dec = await DecodeVinAsync(vin, ct);
                    if (dec == null) return null;
                    mod3Id = _lastMod3Id;
                    vinYear = _lastVinYear;
                }
            }
            if (string.IsNullOrEmpty(mod3Id))
            {
                LastError = "宜配网未解码出车型";
                return null;
            }

            // 同车型结果缓存（10分钟内复用，避免重复请求 20+ 个品牌接口）
            var cacheKey = $"{mod3Id}|{vinYear}";
            if (_partsCache.TryGetValue(cacheKey, out var cached) && cached.Expire > DateTime.UtcNow)
                return cached.Result;

            // 1. 配件筛选树 → 取 传动系统/转向系统/前后桥 三个大分类及其小分类 part_id
            var treeRes = await GetAsync("/super/getSuperModelParams", new Dictionary<string, string?> { ["mod3_id"] = mod3Id }, ct);
            if (!treeRes.Status || treeRes.Data is not { ValueKind: JsonValueKind.Object } treeRoot)
            {
                LastError = treeRes.Error ?? "宜配网配件分类获取失败";
                return null;
            }

            var sons = new List<(string SonId, string SonName)>();
            if (treeRoot.TryGetProperty("part", out var partArr) && partArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var top in partArr.EnumerateArray())
                {
                    var topName = GetStr(top, "part_name");
                    if (!FilterTopCategories.Contains(topName)) continue;
                    if (!top.TryGetProperty("sons", out var sonsEl) || sonsEl.ValueKind != JsonValueKind.Array) continue;
                    foreach (var son in sonsEl.EnumerateArray())
                    {
                        var sid = GetStr(son, "part_id");
                        var sname = GetStr(son, "part_name");
                        if (!string.IsNullOrEmpty(sid) && !sons.Any(x => x.SonId == sid))
                            sons.Add((sid, sname));
                    }
                }
            }
            if (sons.Count == 0)
                return new VinPartPageResult { Current = 1, Pages = 1, Total = 0, Categories = [] };

            var partIds = string.Join(",", sons.Select(s => s.SonId));

            // 2. 中国品牌列表（type=super）
            var brandRes = await GetAsync("/super/getModelBrandSuperList", new Dictionary<string, string?>
            {
                ["type"] = "super",
                ["mod3_id"] = mod3Id,
                ["part_id"] = partIds,
                ["vinYear"] = vinYear
            }, ct);
            if (!brandRes.Status || brandRes.Data is not { ValueKind: JsonValueKind.Array } brandArr)
            {
                LastError = brandRes.Error ?? "宜配网中国品牌获取失败";
                return null;
            }

            var brands = new List<(string ShopId, string Name)>();
            foreach (var b in brandArr.EnumerateArray())
            {
                var shopId = GetStr(b, "shop_id");
                if (string.IsNullOrEmpty(shopId)) continue;
                if (brands.Any(x => x.ShopId == shopId)) continue;
                brands.Add((shopId, GetStr(b, "ssu_name")));
            }
            if (brands.Count == 0)
                return new VinPartPageResult { Current = 1, Pages = 1, Total = 0, Categories = [] };

            // 3. 并行抓取各品牌（店铺）在三大分类下的商品（每页50，最多5页；并发12加快首次加载）
            var perBrand = new List<(string Brand, JsonElement Item)>?[brands.Count];
            using var sem = new SemaphoreSlim(12);
            var tasks = brands.Select(async (brand, idx) =>
            {
                await sem.WaitAsync(ct);
                try
                {
                    var list = new List<(string, JsonElement)>();
                    const int per = 50;
                    for (var p = 1; p <= 5; p++)
                    {
                        var res = await GetAsync("/super/getSuperItem", new Dictionary<string, string?>
                        {
                            ["shopid"] = brand.ShopId,
                            ["mod3_id"] = mod3Id,
                            ["part_id"] = partIds,
                            ["page"] = p.ToString(),
                            ["per"] = per.ToString()
                        }, ct);
                        if (!res.Status || res.Data is not { ValueKind: JsonValueKind.Array } arr) break;
                        var count = 0;
                        foreach (var it in arr.EnumerateArray())
                        {
                            list.Add((brand.Name, it.Clone()));
                            count++;
                        }
                        if (count < per) break;
                    }
                    perBrand[idx] = list;
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "宜配网品牌 {Brand} 商品查询失败", brand.Name);
                    perBrand[idx] = [];
                }
                finally
                {
                    sem.Release();
                }
            });
            await Task.WhenAll(tasks);

            var allItems = perBrand.Where(l => l != null).SelectMany(l => l!).ToList();

            // 4. 按小分类（sons 顺序）分组、映射为配件卡片
            var groups = new List<VinPartCategoryGroup>();
            foreach (var (sonId, sonName) in sons)
            {
                var matched = allItems.Where(x => string.Equals(GetStr(x.Item, "part_name"), sonName, StringComparison.Ordinal)).ToList();
                if (matched.Count == 0) continue;
                var group = new VinPartCategoryGroup
                {
                    TenantCategoryId = long.TryParse(sonId, out var cid) ? cid : 0,
                    CategoryName = sonName
                };
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var (brand, item) in matched)
                {
                    var card = MapProduct(item, brand, sonName);
                    var key = $"{card.Id}|{card.Model}|{card.Name}";
                    if (!seen.Add(key)) continue;
                    group.Products.Add(card);
                }
                if (group.Products.Count > 0) groups.Add(group);
            }

            var result = new VinPartPageResult
            {
                Current = 1,
                Pages = 1,
                Total = groups.Sum(g => g.Products.Count),
                Categories = groups
            };
            _partsCache[cacheKey] = (DateTime.UtcNow.Add(PartsCacheDuration), result);
            return result;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "宜配网配件查询异常: {Vin}", vin);
            LastError = "宜配网配件查询异常";
            return null;
        }
    }

    private static VinPartCard MapProduct(JsonElement it, string brandFallback, string categoryName)
    {
        var zb = "";
        var mains = new List<string>();
        if (it.TryGetProperty("num", out var numArr) && numArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var n in numArr.EnumerateArray())
            {
                var type = GetStr(n, "type");
                var display = GetStr(n, "display");
                if (string.IsNullOrEmpty(display)) continue;
                if (string.Equals(type, "zb", StringComparison.OrdinalIgnoreCase))
                {
                    if (string.IsNullOrEmpty(zb)) zb = display;
                }
                else if (string.Equals(type, "main", StringComparison.OrdinalIgnoreCase))
                {
                    if (!mains.Contains(display)) mains.Add(display);
                }
            }
        }

        var pics = new List<string>();
        if (it.TryGetProperty("pic", out var picArr) && picArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var p in picArr.EnumerateArray())
            {
                var u = p.GetString();
                if (!string.IsNullOrEmpty(u)) pics.Add(u!);
            }
        }

        var brandName = GetStr(it, "prb_name");
        if (string.IsNullOrEmpty(brandName)) brandName = brandFallback;
        var notes = GetStr(it, "pro_sel_des");
        if (string.IsNullOrEmpty(notes)) notes = GetStr(it, "mod3_para");

        return new VinPartCard
        {
            Id = long.TryParse(GetStr(it, "pro_id"), out var pid) ? pid : 0,
            Name = GetStr(it, "pro_name"),
            Model = string.IsNullOrEmpty(zb) ? mains.FirstOrDefault() ?? "" : zb,
            PartNumber = mains.Count > 0 ? string.Join(", ", mains) : null,
            ImgUrlList = pics,
            TenantBrandName = brandName,
            TenantCategoryName = categoryName,
            Notes = string.IsNullOrEmpty(notes) ? null : notes,
            SourceName = YipartsSourceName
        };
    }

    /// <summary>宜配网不支持按配件编号/关键词全库搜索</summary>
    public Task<VinPartPageResult?> SearchByKeywordAsync(string keyword, int page = 1, CancellationToken ct = default)
        => Task.FromResult<VinPartPageResult?>(null);

    /// <summary>宜配网无「适配车型」接口</summary>
    public Task<List<VinAdaptVehicleBrand>> GetAdaptVehiclesAsync(long productId, CancellationToken ct = default)
        => Task.FromResult(new List<VinAdaptVehicleBrand>());

    #endregion
}
