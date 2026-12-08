using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace QP11.Core.Entities;

/// <summary>
/// 工厂内部编号绑定（part_factory_no 表）
/// 一个配件（partid）可绑定多个工厂内部编号，用于工厂发货表格入库时按内部编号匹配配件
/// </summary>
[Table("part_factory_no")]
public class PartFactoryNo
{
    [Key]
    [Column("id")]
    public long Id { get; set; }

    /// <summary>配件 ID（关联 part_data.partid）</summary>
    [Column("partid")]
    public long Partid { get; set; }

    /// <summary>工厂内部编号（全库唯一）</summary>
    [Column("factory_no")]
    public string? FactoryNo { get; set; }

    /// <summary>工厂名称（可选，用于区分多家工厂）</summary>
    [Column("factory_name")]
    public string? FactoryName { get; set; }

    [Column("create_time")]
    public DateTime? CreateTime { get; set; }
}
