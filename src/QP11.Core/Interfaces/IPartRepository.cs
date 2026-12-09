using System.Collections.Generic;
using System.Data;
using System.Threading.Tasks;
using QP11.Core.Entities;
using QP11.Core.Models;

namespace QP11.Core.Interfaces;

public interface IPartRepository : IRepository<PartData>
{
    Task<PartData?> GetByIdAsync(long partid);
    Task<PagedResult<PartData>> GetPagedAsync(PartQueryCriteria criteria, int page = 1, int pageSize = 50);
    Task<IEnumerable<PartData>> SearchAsync(string keyword);
    new Task<int> InsertAsync(PartData entity, IDbTransaction? transaction = null);
    Task<int> UpdateAsync(PartData entity);
    Task<int> LogicDeleteAsync(long partid);
    Task<int> IncreaseStockAsync(long partid, decimal quantity, IDbTransaction? transaction = null, IDbConnection? conn = null);
    Task<int> DecreaseStockAsync(long partid, decimal quantity, IDbTransaction? transaction = null, IDbConnection? conn = null);
    /// <summary>更新库存售价（part_stock.lsprice/pfprice，0 表示不修改对应价格）</summary>
    Task<int> UpdatePricesAsync(long partid, decimal? lsprice, decimal? pfprice, IDbTransaction? transaction = null, IDbConnection? conn = null);
    /// <summary>更新配件单位（part_data.unit，空值不更新，避免覆盖档案原有单位）</summary>
    Task<int> UpdateUnitAsync(long partid, string? unit, IDbTransaction? transaction = null, IDbConnection? conn = null);
    /// <summary>更新配件分类（part_data.[class]，空值不更新，避免覆盖档案原有分类）</summary>
    Task<int> UpdateClassAsync(long partid, string? className, IDbTransaction? transaction = null, IDbConnection? conn = null);
    Task<PartStock?> GetStockByIdAsync(long partId, IDbTransaction? transaction = null, IDbConnection? conn = null);
    /// <summary>库存配件列表。includeNoStockParts=true 时（采购/借货选配件）同时返回仅存在于档案、无库存行的新配件</summary>
    Task<IEnumerable<PartStockDisplay>> GetStockListAsync(string? keyword = null, int top = 0, bool includeNoStockParts = false);
    Task<IEnumerable<PartStockDisplay>> GetStockListAdvancedAsync(string? partNo = null, string? partName = null, string? partNamePy = null, string? cartype = null, string? cartypePy = null, string? className = null, string? classPy = null, int queryMode = 3, bool includeNoStockParts = false);
    /// <summary>标签打印数据查询：三条件（编码/名称/车型），按仓位、零件编码排序</summary>
    Task<IEnumerable<PartStockDisplay>> GetLabelItemsAsync(string? partNo = null, string? partName = null, string? cartype = null, int top = 0);
    /// <summary>按多个配件编号精确查询（用于多条件查询弹窗）</summary>
    Task<IEnumerable<PartStockDisplay>> GetStockListByCodesAsync(IEnumerable<string> partNos, bool includeNoStockParts = false);
    Task<long> GetOrCreateWasteStockAsync(long originalPartId, int quantity, IDbTransaction? transaction = null, IDbConnection? conn = null);
    Task DecreaseWasteStockAsync(long originalPartId, int quantity, IDbTransaction? transaction = null, IDbConnection? conn = null);
    Task<Dictionary<long, PartData>> GetByIdsAsync(IEnumerable<long> partIds);
    /// <summary>全部库存数量映射（partid → 多仓位库存合计；编号绑定窗口库存列用）</summary>
    Task<Dictionary<long, long>> GetStockAmountMapAsync();
    Task<IEnumerable<StockAlertItem>> GetStockAlertItemsAsync();
    Task<int> UpdateWarningAsync(long partId, decimal warning);
    Task<List<PinyinFixRow>> GetMissingPinyinAsync();
    Task<int> UpdatePinyinAsync(long partId, string? namePy, string? cartypePy);
}
