using System;
using System.Data;
using System.Data.Common;
using System.Threading.Tasks;
using Dapper;
using QP11.Core.Exceptions;
using QP11.Data.Infrastructure;

namespace QP11.Services;

/// <summary>
/// 库存直接修改服务：把 part_stock.amount 改为指定数量，并把差异写入 stock_adjust_log 留痕。
/// 留痕只在各"进货历史"查询中合并展示（供应商显示为"库存修改"），不生成采购单，
/// 不影响采购管理、采购明细与财务统计。
/// 数据表由程序启动时自动创建（SQL Server 2000 兼容）。
/// </summary>
public class StockAdjustService
{
    private const string TableName = "stock_adjust_log";

    /// <summary>进货历史里库存修改记录的供应商显示名</summary>
    public const string HistoryLabel = "库存修改";

    /// <summary>建表任务缓存，进程内只执行一次（并发安全）</summary>
    private static Task? _ensureTask;
    private static readonly object EnsureLock = new();

    /// <summary>表存在性缓存（仅在确认存在时置 true，避免建表未完成时被永久跳过）</summary>
    private static bool _tableConfirmed;

    /// <summary>创建并异步打开连接，避免 UI 线程同步阻塞</summary>
    protected async Task<DbConnection> CreateConnectionAsync()
    {
        var db = DatabaseFactory.Create();
        if (db.State != ConnectionState.Open)
            await db.OpenAsync();
        return db;
    }

    /// <summary>确保留痕表存在。首次调用检测数据库并自动建表，之后直接复用已完成的 Task。</summary>
    public Task EnsureTableAsync()
    {
        if (_ensureTask != null) return _ensureTask;
        lock (EnsureLock)
        {
            _ensureTask ??= EnsureTableCoreAsync();
        }
        return _ensureTask;
    }

    private async Task EnsureTableCoreAsync()
    {
        try
        {
            using var db = await CreateConnectionAsync();
            if (await TableExistsCoreAsync(db))
            {
                _tableConfirmed = true;
                return;
            }

            // 字段：修改前后的库存 + 差异（正增负减），用于审计留痕
            await db.ExecuteAsync(@"CREATE TABLE stock_adjust_log (
                id bigint IDENTITY(1,1) NOT NULL,
                partid bigint NULL,
                partno varchar(200) NULL,
                name varchar(200) NULL,
                amount bigint NULL,
                before_amount bigint NULL,
                after_amount bigint NULL,
                [operator] varchar(20) NULL,
                memo varchar(255) NULL,
                datetime datetime NULL CONSTRAINT DF_stock_adjust_log_datetime DEFAULT (GETDATE()),
                CONSTRAINT PK_stock_adjust_log PRIMARY KEY (id)
            )");
            await db.ExecuteAsync(
                "CREATE INDEX IX_stock_adjust_log_partid ON stock_adjust_log (partid)");
            _tableConfirmed = true;
        }
        catch
        {
            // 建表失败时清除缓存，允许下次访问重试
            _ensureTask = null;
            throw;
        }
    }

    private static async Task<bool> TableExistsCoreAsync(DbConnection db)
        => await db.ExecuteScalarAsync<int>(
               "SELECT COUNT(1) FROM sysobjects WHERE name = @TableName AND xtype = 'U'",
               new { TableName }) > 0;

    /// <summary>
    /// 进货历史查询用：判断留痕表是否可用（确认存在后进程内缓存；
    /// 未确认时每次检测，避免启动建表尚未完成导致历史里永久看不到库存修改记录）
    /// </summary>
    public static async Task<bool> TableExistsAsync(DbConnection db)
    {
        if (_tableConfirmed) return true;
        _tableConfirmed = await TableExistsCoreAsync(db);
        return _tableConfirmed;
    }

    /// <summary>
    /// 把库存改为指定数量。差异为 0 时不写留痕，返回 Delta=0。
    /// 事务内用 UPDLOCK 读取当前库存，避免与销售/采购并发扣减时丢失更新。
    /// </summary>
    public async Task<StockAdjustResult> AdjustAsync(long partid, long newAmount, string? operatorName)
    {
        if (newAmount < 0)
            throw new BusinessRuleException("库存数量不能小于 0");

        await EnsureTableAsync();

        using var db = await CreateConnectionAsync();
        using var tran = db.BeginTransaction();
        try
        {
            var before = await db.ExecuteScalarAsync<long?>(
                "SELECT ISNULL(amount, 0) FROM part_stock WITH (UPDLOCK, HOLDLOCK) WHERE partid = @Partid",
                new { Partid = partid }, tran);
            if (before == null)
                throw new BusinessRuleException("该配件没有库存记录，无法修改库存");

            var delta = newAmount - before.Value;
            if (delta == 0)
            {
                tran.Commit();
                return new StockAdjustResult { Before = before.Value, After = newAmount, Delta = 0 };
            }

            var partno = await db.ExecuteScalarAsync<string?>(
                "SELECT partno FROM part_data WHERE partid = @Partid", new { Partid = partid }, tran);
            var name = await db.ExecuteScalarAsync<string?>(
                "SELECT name FROM part_data WHERE partid = @Partid", new { Partid = partid }, tran);

            await db.ExecuteAsync(
                "UPDATE part_stock SET amount = @After WHERE partid = @Partid",
                new { After = newAmount, Partid = partid }, tran);

            await db.ExecuteAsync(
                $@"INSERT INTO {TableName} (partid, partno, name, amount, before_amount, after_amount, [operator], datetime)
                   VALUES (@Partid, @Partno, @Name, @Amount, @Before, @After, @Operator, GETDATE())",
                new
                {
                    Partid = partid,
                    Partno = partno,
                    Name = name,
                    Amount = delta,
                    Before = before.Value,
                    After = newAmount,
                    Operator = operatorName
                }, tran);

            tran.Commit();
            return new StockAdjustResult { Before = before.Value, After = newAmount, Delta = delta };
        }
        catch
        {
            tran.Rollback();
            throw;
        }
    }
}

/// <summary>库存修改结果：修改前后数量与差异（正增负减）</summary>
public sealed class StockAdjustResult
{
    public long Before { get; init; }
    public long After { get; init; }
    public long Delta { get; init; }
}
