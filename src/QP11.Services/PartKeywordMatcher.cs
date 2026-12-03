using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using QP11.Core.Entities;

namespace QP11.Services;

/// <summary>
/// 配件筛选词解析：把客户口语（前减总成 / 下摆臂 / 拉杆）映射到配件词族，
/// 用于 VIN 适配清单的按品类过滤。词族依据 part_data.name 与 318car 分类名整理。
/// </summary>
public static class PartKeywordMatcher
{
    public sealed class Result
    {
        /// <summary>命中的词族显示名（如：前减、下摆臂、拉杆）</summary>
        public List<string> Terms { get; } = [];

        /// <summary>是否有筛选词并实际过滤</summary>
        public bool Applied { get; set; }

        /// <summary>有筛选词但没命中任何配件，已回退为全部</summary>
        public bool Fallback { get; set; }

        /// <summary>清洗后的筛选文本</summary>
        public string CleanText { get; set; } = "";
    }

    private sealed record Family(string Display, string[] Aliases);

    // 顺序有意义：具体的词族在前，泛化的词族在后（命中具体词族时会剔除泛化词族）
    private static readonly Family[] Families =
    [
        new("前减", ["前减", "前减震", "前减振", "前避震", "前减器"]),
        new("后减", ["后减", "后减震", "后减振", "后避震", "后减器"]),
        new("减震器", ["减震", "减振", "避震", "减震器", "减振器"]),
        new("下摆臂", ["下摆臂", "下悬挂", "下三角臂", "下控制臂"]),
        new("上摆臂", ["上摆臂", "上悬挂", "上三角臂", "上控制臂"]),
        new("摆臂", ["摆臂"]),
        new("拉杆", ["拉杆", "横拉杆", "转向拉杆", "直拉杆", "平衡杆", "稳定杆", "防倾杆"]),
        new("平衡杆", ["平衡杆", "稳定杆", "防倾杆", "开口胶"]),
        new("球头", ["球头"]),
        new("半轴", ["半轴", "球笼", "传动轴"]),
        new("轴承", ["轴承"]),
        new("顶胶", ["顶胶"]),
        new("方向机", ["方向机", "转向机", "方向器"]),
        new("弹簧", ["弹簧"]),
        new("防尘套", ["防尘套", "防尘罩", "尘套"]),
        new("助力泵", ["助力泵"]),
        new("修包", ["修包", "修理包"]),
    ];

    // 具体词族命中时，剔除对应的泛化词族（避免“下摆臂”又命中“上摆臂”）
    private static readonly Dictionary<string, string[]> GenericBySpecific = new()
    {
        ["摆臂"] = ["下摆臂", "上摆臂"],
        ["减震器"] = ["前减", "后减"],
    };

    // 长词在前，避免“价格多少”被“价格”先切碎
    private static readonly string[] Fillers =
    [
        "车架号", "这个车子", "这个车", "这台车", "这辆车", "价格多少", "什么价格", "多少钱",
        "有没有", "有货吗", "有吗", "查询一下", "查一下", "看一下", "报个价", "报个价格",
        "价格", "报价", "现货", "库存", "一套", "一对", "左右", "两个", "一个",
        "帮我", "帮忙", "麻烦", "请问", "查询", "看看", "这个", "那个", "多少",
        "谢谢", "老板", "需要", "钱", "的", "了", "吗", "呢", "啊", "呀",
        "请", "帮", "查", "看", "要", "车",
    ];

    /// <summary>清洗消息文本：去 VIN、@、询问词与标点，保留品类词。</summary>
    public static string Clean(string? content, string vin)
    {
        var s = content ?? "";
        if (!string.IsNullOrWhiteSpace(vin))
            s = Regex.Replace(s, Regex.Escape(vin), " ", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"@\S+", " ");
        foreach (var filler in Fillers)
            s = s.Replace(filler, " ", StringComparison.OrdinalIgnoreCase);
        s = Regex.Replace(s, @"[\s\p{P}\p{S}]+", " ");
        return s.Trim();
    }

    /// <summary>
    /// 按筛选词过滤配件对（分类, 卡片）。术语为空时原样返回；
    /// 有术语但没命中时回退为全部（Fallback=true），由调用方决定是否提示。
    /// </summary>
    public static Result Filter(List<(string Category, VinPartCard Card)> items,
                                string? content, string vin)
    {
        var result = new Result { CleanText = Clean(content, vin) };
        if (result.CleanText.Length == 0 || items.Count == 0)
            return result;

        var selected = Families
            .Where(f => f.Aliases.Any(a => result.CleanText.Contains(a, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        if (selected.Count > 0)
        {
            var displays = selected.Select(f => f.Display).ToList();
            foreach (var (generic, specifics) in GenericBySpecific)
                if (specifics.Any(displays.Contains))
                    selected.RemoveAll(f => f.Display == generic);

            result.Terms.AddRange(selected.Select(f => f.Display));

            var filtered = items.Where(x => selected.Any(f => Matches(x, f.Aliases))).ToList();
            if (filtered.Count > 0)
            {
                items.Clear();
                items.AddRange(filtered);
                result.Applied = true;
                return result;
            }

            result.Fallback = true;
            return result;
        }

        // 没有命中词族：用剩余文本直接做包含匹配（覆盖词表外的配件名）
        var raw = items.Where(x => Matches(x, [result.CleanText])).ToList();
        if (raw.Count > 0)
        {
            items.Clear();
            items.AddRange(raw);
            result.Terms.Add(result.CleanText);
            result.Applied = true;
            return result;
        }

        result.Fallback = true;
        return result;
    }

    private static bool Matches((string Category, VinPartCard Card) item, IEnumerable<string> aliases)
    {
        var text = $"{item.Category} {item.Card.Name} {item.Card.TenantCategoryName}";
        return aliases.Any(a => !string.IsNullOrWhiteSpace(a)
                                && text.Contains(a, StringComparison.OrdinalIgnoreCase));
    }
}
