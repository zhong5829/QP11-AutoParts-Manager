using System;

namespace QP11.Core.Models;

/// <summary>
/// 销售明细查询行（GetDetailListAsync 强类型返回，替代 dynamic 行；
/// 属性名与 SQL 列别名一一对应，Dapper 大小写不敏感直接映射）
/// </summary>
public class SellDetailRow
{
    public string Sn { get; set; } = "";
    public long? Partid { get; set; }
    public string? Partno { get; set; }
    public string? Name { get; set; }
    public long? Amount { get; set; }
    public decimal? Price { get; set; }
    public decimal? BillPrice { get; set; }
    public string? Cartype { get; set; }
    public string? CarMark { get; set; }
    public string? Memo { get; set; }
    public DateTime? Datetime { get; set; }
    public string? Unit { get; set; }
    public decimal? Stotal { get; set; }
    public decimal? Btotal { get; set; }
    public long? Id { get; set; }
    public string? Tsn { get; set; }
    public string? Type { get; set; }
    public string? Place { get; set; }
    public int? Flag { get; set; }
    public int? Cb { get; set; }
    public string? PartTh { get; set; }
    public string? PartGg { get; set; }
    public string? PartCclb { get; set; }
    public int? BillFlag { get; set; }
    public string? Client { get; set; }
    public string? Worker { get; set; }
}
