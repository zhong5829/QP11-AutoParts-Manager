using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using QP11.Core.Constants;
using QP11.Data.Infrastructure;

namespace QP11.Services;

/// <summary>月结客户年度对账行（客户 × 12 个月未做账金额）</summary>
public class MonthlyFinanceRow
{
    public string? Cid { get; set; }
    public string? Name { get; set; }
    /// <summary>月份未做账金额（下标 0=1月），无单据为 0</summary>
    public decimal[] Months { get; set; } = new decimal[12];

    /// <summary>年度备注（client_finance_note）</summary>
    public string? Note { get; set; }

    public decimal Total => Months.Sum();
}

/// <summary>
/// 新版财务管理（客户分类年度对账）服务，按客户分类（外地月结/虹梅月结等）出年度对账表。
/// 金额口径：每月未做账金额 = bill_sell.arrear（单据挂账字段，与销售明细/一键做账一致）。
/// 做账后 arrear 清零，对应月份金额自动减少；退货负单 arrear 为负自然冲减。
/// 注意不能用 arrearage.total-charge（欠款表）——老系统收款只更新 charge 不清单据 arrear，
/// 两套记录不同步，欠款表口径会误显示 0。
/// </summary>
public class MonthlyFinanceService
{
    private const string NoteTable = "client_finance_note";

    /// <summary>建表任务缓存，进程内只执行一次（并发安全）</summary>
    private static Task? _ensureTask;
    private static readonly object EnsureLock = new();

    /// <summary>创建并异步打开连接，避免 UI 线程同步阻塞</summary>
    protected async Task<DbConnection> CreateConnectionAsync()
    {
        var db = DatabaseFactory.Create();
        if (db.State != ConnectionState.Open)
            await db.OpenAsync();
        return db;
    }

    /// <summary>确保备注表存在。首次调用检测数据库并自动建表，之后直接复用已完成的 Task。</summary>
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
            var exists = await db.ExecuteScalarAsync<int>(
                "SELECT COUNT(1) FROM sysobjects WHERE name = @Table AND xtype = 'U'",
                new { Table = NoteTable });
            if (exists > 0) return;

            await db.ExecuteAsync($@"CREATE TABLE {NoteTable} (
                id bigint IDENTITY(1,1) NOT NULL,
                cid varchar(20) NOT NULL,
                year int NOT NULL,
                note varchar(500) NULL,
                CONSTRAINT PK_{NoteTable} PRIMARY KEY (id)
            )");
            await db.ExecuteAsync(
                $"CREATE UNIQUE INDEX UX_{NoteTable}_cid_year ON {NoteTable} (cid, year)");
        }
        catch
        {
            _ensureTask = null;
            throw;
        }
    }

    /// <summary>
    /// 查询客户年度对账数据（客户列表 + 每月未做账金额 + 备注），按分类过滤（外地月结/虹梅月结共用）。
    /// 客户 = client_infor.level = 指定分类，窗口端按拼音排序。
    /// ODBC 假异步：整段在线程池执行，避免 UI 线程阻塞。
    /// </summary>
    public async Task<List<MonthlyFinanceRow>> GetMonthlyFinanceAsync(int year, string category)
    {
        var start = new DateTime(year, 1, 1);
        var end = start.AddYears(1);
        return await System.Threading.Tasks.Task.Run(async () =>
        {
            using var db = await CreateConnectionAsync();
            await EnsureTableAsync();

            // 1. 指定分类客户（中文条件参数化，字面量经驱动转码可能失配）
            var clients = (await db.QueryAsync<(string Cid, string Name)>(
                @"SELECT CAST(cid AS varchar(20)) AS Item1, name AS Item2
                  FROM client_infor
                  WHERE ISNULL(level, '') = @Lv",
                new { Lv = category })).ToList();
            if (clients.Count == 0) return new List<MonthlyFinanceRow>();

            // 2. 按客户×月份聚合"未做账"金额 = bill_sell.arrear（单据挂账字段，与销售明细/一键做账一致）。
            //    不要用 arrearage.total-charge——老系统收款只更新 charge 不清 arrear，两套记录不同步，
            //    欠款表口径会显示 0 而单据实际还挂着账（实测 03310：欠款表口径全 0、arrear 口径 1月10531 与参考表一致）。
            //    客户过滤用 INNER JOIN client_infor（主键 seek），分类客户多时不能用 IN @Cids 大参数列表
            //    （SQL Server 2000 处理超大 IN 服务器端出错断开连接，散单 2000+ 客户实测炸）
            var sums = (await db.QueryAsync<(string Cid, int M, decimal Owe)>(
                @"SELECT CAST(bs.client AS varchar(20)) AS Item1,
                         MONTH(bs.datetime) AS Item2,
                         SUM(ISNULL(bs.arrear, 0)) AS Item3
                  FROM bill_sell bs
                  INNER JOIN client_infor c ON c.cid = bs.client
                  WHERE ISNULL(c.level, '') = @Lv
                    AND ISNULL(bs.flag, 0) <> -1
                    AND bs.datetime >= @Start AND bs.datetime < @End
                  GROUP BY bs.client, MONTH(bs.datetime)",
                new { Lv = category, Start = start, End = end })).ToList();

            // 3. 备注（客户×年度一条）
            var notes = (await db.QueryAsync<(string Cid, string? Note)>(
                $"SELECT CAST(cid AS varchar(20)) AS Item1, note AS Item2 FROM {NoteTable} WHERE year = @Year",
                new { Year = year })).ToDictionary(r => r.Cid, r => r.Note);

            var sumMap = sums
                .GroupBy(s => s.Cid)
                .ToDictionary(g => g.Key, g => g.ToList());
            var rows = new List<MonthlyFinanceRow>(clients.Count);
            foreach (var c in clients)
            {
                var row = new MonthlyFinanceRow { Cid = c.Cid, Name = c.Name };
                if (sumMap.TryGetValue(c.Cid, out var monthRows))
                {
                    foreach (var m in monthRows)
                    {
                        if (m.M >= 1 && m.M <= 12)
                            row.Months[m.M - 1] = m.Owe;
                    }
                }
                if (notes.TryGetValue(c.Cid, out var note))
                    row.Note = note;
                rows.Add(row);
            }
            return rows;
        });
    }

    /// <summary>
    /// 散单页：按分类客户聚合指定日期范围的未做账金额（bill_sell.arrear 按客户合计，
    /// 与月结/虹梅对账口径一致；金额负数为退货冲减），带客户名称和最早未结账单据日期
    /// （MIN(arrear&lt;&gt;0 的单据日期)，用于超期行标记：超1个月黄、超3个月红）。
    /// 客户过滤用 INNER JOIN client_infor（主键 seek）——分类客户多（2000+）时不能用
    /// IN @Cids 大参数列表，SQL Server 2000 处理超大 IN 直接服务器端出错断开连接
    /// </summary>
    public async Task<List<(string Cid, string Name, decimal Amount, DateTime? OldestOpenDate)>> GetArrearTotalsAsync(string category, DateTime start, DateTime end)
    {
        return await System.Threading.Tasks.Task.Run(async () =>
        {
            using var db = await CreateConnectionAsync();
            var clients = (await db.QueryAsync<(string Cid, string Name)>(
                @"SELECT CAST(cid AS varchar(20)) AS Item1, name AS Item2
                  FROM client_infor
                  WHERE ISNULL(level, '') = @Lv",
                new { Lv = category })).ToList();
            if (clients.Count == 0) return new List<(string, string, decimal, DateTime?)>();

            var sums = (await db.QueryAsync<(string Cid, decimal Amount, DateTime? Oldest)>(
                @"SELECT CAST(bs.client AS varchar(20)) AS Item1,
                         SUM(ISNULL(bs.arrear, 0)) AS Item2,
                         MIN(CASE WHEN ISNULL(bs.arrear, 0) <> 0 THEN bs.datetime END) AS Item3
                  FROM bill_sell bs
                  INNER JOIN client_infor c ON c.cid = bs.client
                  WHERE ISNULL(c.level, '') = @Lv
                    AND ISNULL(bs.flag, 0) <> -1
                    AND bs.datetime >= @Start AND bs.datetime < @End
                  GROUP BY bs.client",
                new { Lv = category, Start = start, End = end }))
                .ToDictionary(r => r.Cid, r => (r.Amount, r.Oldest));
            return clients.Select(c =>
            {
                var has = sums.TryGetValue(c.Cid, out var v);
                return (c.Cid, c.Name, has ? v.Amount : 0m, has ? v.Oldest : (DateTime?)null);
            }).ToList();
        });
    }

    /// <summary>按年份读取全部备注（散单页用：cid → note）</summary>
    public async Task<Dictionary<string, string?>> GetNotesByYearAsync(int year)
    {
        await EnsureTableAsync();
        using var db = await CreateConnectionAsync();
        var rows = await db.QueryAsync<(string Cid, string? Note)>(
            $"SELECT CAST(cid AS varchar(20)) AS Item1, note AS Item2 FROM {NoteTable} WHERE year = @Year",
            new { Year = year });
        return rows.ToDictionary(r => r.Cid, r => r.Note);
    }

    /// <summary>
    /// 按传入的客户 cid 列表聚合指定日期范围的单数/金额（跳转销售明细对账用，
    /// 客户集合与日期范围由调用方按筛选结果/页签语义传入；单数=COUNT(DISTINCT sn)，
    /// 金额=SUM(bs.total)，与排行榜同口径）。
    /// cids 可能达 2000+：按 250 个/批分片查询合并，规避 SQL Server 2000 超大 IN 参数列表
    /// 服务器端出错断开连接（2000 参数实测直接炸连接）
    /// </summary>
    public async Task<List<(string Cid, int SellCount, decimal TotalAmount)>> GetClientStatsAsync(List<string> cids, DateTime start, DateTime end)
    {
        if (cids.Count == 0) return new List<(string, int, decimal)>();
        // ODBC 假异步：整段甩到线程池，避免 UI 线程阻塞
        return await System.Threading.Tasks.Task.Run(async () =>
        {
            using var db = await CreateConnectionAsync();
            var result = new List<(string Cid, int Cnt, decimal Total)>();
            const int batchSize = 250;
            for (int i = 0; i < cids.Count; i += batchSize)
            {
                var batch = cids.Skip(i).Take(batchSize).ToList();
                var batchRows = (await db.QueryAsync<(string Cid, int Cnt, decimal Total)>(
                    @"SELECT CAST(bs.client AS varchar(20)) AS Item1,
                             COUNT(DISTINCT bs.sn) AS Item2,
                             SUM(bs.total) AS Item3
                      FROM bill_sell bs
                      WHERE ISNULL(bs.flag, 0) <> -1
                        AND bs.datetime >= @Start AND bs.datetime < @End
                        AND bs.client IN @Cids
                      GROUP BY bs.client",
                    new { Start = start, End = end, Cids = batch }));
                result.AddRange(batchRows);
            }
            return result;
        });
    }

    /// <summary>保存客户年度备注（存在则更新，不存在则插入；SQL 2000 无 MERGE，先查后写）</summary>
    public async Task<string?> SaveNoteAsync(string cid, int year, string? note)
    {
        await EnsureTableAsync();
        using var db = await CreateConnectionAsync();
        var exists = await db.ExecuteScalarAsync<int>(
            $"SELECT COUNT(1) FROM {NoteTable} WHERE cid = @Cid AND year = @Year",
            new { Cid = cid, Year = year });
        if (exists > 0)
        {
            await db.ExecuteAsync(
                $"UPDATE {NoteTable} SET note = @Note WHERE cid = @Cid AND year = @Year",
                new { Cid = cid, Year = year, Note = note });
        }
        else
        {
            await db.ExecuteAsync(
                $"INSERT INTO {NoteTable} (cid, year, note) VALUES (@Cid, @Year, @Note)",
                new { Cid = cid, Year = year, Note = note });
        }
        return null;
    }
}
