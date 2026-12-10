namespace QP11.Core.Constants;

/// <summary>
/// 客户分类（复用 client_infor.level 字段，原"等级"语义废弃——实测 3276 条客户 level 全空零迁移）。
/// 虹梅/月结/散单三个分类对应后续财务系统的三个独立账务板块。
/// </summary>
public static class ClientCategory
{
    public const string HongMei = "虹梅";
    public const string Monthly = "月结";
    public const string Loose = "散单";

    /// <summary>全部分类（下拉/筛选用）</summary>
    public static readonly string[] All = { HongMei, Monthly, Loose };
}
