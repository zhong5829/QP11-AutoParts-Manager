using System;
using System.Collections.Generic;
using System.Data;
using System.Threading.Tasks;
using QP11.Core.Entities;
using QP11.Core.Models;

namespace QP11.Core.Interfaces;

public interface ISellRepository : IRepository<BillSell>
{
    Task<BillSell?> GetBySnAsync(string sn);
    Task<IEnumerable<BillSell>> GetListAsync(DateTime? startDate = null, DateTime? endDate = null, string? client = null);
    Task<IEnumerable<DetailSell>> GetDetailsAsync(string sn);
    Task<int> InsertBillAsync(BillSell bill, IDbTransaction? transaction = null);
    Task<int> InsertDetailAsync(DetailSell detail, IDbTransaction? transaction = null);
    Task<int> InsertDetailsAsync(IEnumerable<DetailSell> details, IDbTransaction? transaction = null);
    Task<int> UpdateAsync(BillSell bill);
    new Task<int> UpdateAsync(BillSell bill, IDbTransaction? transaction);
    Task<int> UpdateBillStatusAsync(string sn, int flag, IDbTransaction? transaction = null);
    Task<int> UpdateMemoAsync(string sn, string memo);
    Task<int> LogicDeleteBillAsync(string sn);
    /// <summary>物理删除销售单头（作废单据时与明细、欠款在同一事务内删除）</summary>
    Task<int> DeleteBillAsync(string sn, IDbTransaction? transaction = null);
    Task<int> DeleteDetailsAsync(string sn);
    Task<int> DeleteDetailsAsync(string sn, IDbTransaction? transaction);
    Task<IEnumerable<SellDetailRow>> GetDetailListAsync(DateTime? startDate = null, DateTime? endDate = null, string? client = null, string? worker = null);
    /// <summary>按客户名称关键字解析 cid 列表（客户筛选两步化第一步）</summary>
    Task<List<string>> GetClientCidsByKeywordAsync(string? keyword);
    /// <summary>反查发生过退货的销售单号集合（退货单明细 tsn 指向原销售单，不带日期条件）</summary>
    Task<IEnumerable<string>> GetReturnedSourceSnsAsync(DateTime? startDate, DateTime? endDate);
    /// <summary>判断单张销售单是否发生过退货（编辑验证用）</summary>
    Task<bool> IsReturnedSourceSnAsync(string sn);
    /// <summary>获取今日配件销售排行（按销量降序，top<=0 显示全部，含实时库存）</summary>
    Task<IEnumerable<dynamic>> GetTodayPartsRankingAsync(DateTime today, int top = 0);
    Task<IEnumerable<ArrearBillInfo>> GetArrearBillsAsync(IEnumerable<string> sns);
    Task<IEnumerable<ArrearBillInfo>> GetArrearBillsAllAsync(IEnumerable<string> sns);
    /// <summary>一键做账：挂账转已收款；noteSn/noteText 非空时同事务内向目标单备注追加做账信息</summary>
    Task<int> BatchSettleArrearAsync(IEnumerable<string> sns, string payMethod, string? noteSn = null, string? noteText = null);
    Task<(IEnumerable<dynamic> Data, int Total)> GetPagedOrdersAsync(DateTime? start, DateTime? end, string? client, int page, int pageSize);
}
