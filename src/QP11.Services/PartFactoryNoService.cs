using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using QP11.Core.Entities;
using QP11.Data.Infrastructure;

namespace QP11.Services;

/// <summary>
/// 工厂内部编号绑定服务
/// 数据存储于 part_factory_no 表，一个配件可绑定多个工厂内部编号；
/// 所有数据访问前自动确保存储表存在（进程内仅建表一次，SQL Server 2000 兼容）
/// </summary>
public class PartFactoryNoService
{
    private const string TableName = "part_factory_no";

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

    /// <summary>确保存储表存在。首次调用检测数据库并自动建表，之后直接复用已完成的 Task。</summary>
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
                "SELECT COUNT(1) FROM sysobjects WHERE name = @TableName AND xtype = 'U'",
                new { TableName });
            if (exists > 0) return;

            await db.ExecuteAsync($@"CREATE TABLE {TableName} (
                id bigint IDENTITY(1,1) NOT NULL,
                partid bigint NOT NULL,
                factory_no varchar(60) NOT NULL,
                factory_name varchar(60) NULL,
                create_time datetime NULL CONSTRAINT DF_{TableName}_create_time DEFAULT (GETDATE()),
                CONSTRAINT PK_{TableName} PRIMARY KEY (id)
            )");

            // 唯一索引兜底：防止并发下同一内部编号被重复绑定
            await db.ExecuteAsync(
                $"CREATE UNIQUE INDEX UX_{TableName}_no ON {TableName} (factory_no)");
        }
        catch
        {
            // 建表失败时清除缓存，允许下次访问重试
            _ensureTask = null;
            throw;
        }
    }

    /// <summary>获取全部绑定记录</summary>
    public async Task<List<PartFactoryNo>> GetAllAsync()
    {
        await EnsureTableAsync();
        using var db = await CreateConnectionAsync();
        return (await db.QueryAsync<PartFactoryNo>(
            $"SELECT id, partid, factory_no, factory_name, create_time FROM {TableName}")).ToList();
    }

    /// <summary>获取指定配件的全部绑定记录</summary>
    public async Task<List<PartFactoryNo>> GetByPartIdAsync(long partid)
    {
        await EnsureTableAsync();
        using var db = await CreateConnectionAsync();
        return (await db.QueryAsync<PartFactoryNo>(
            $"SELECT id, partid, factory_no, factory_name, create_time FROM {TableName} WHERE partid = @Partid",
            new { Partid = partid })).ToList();
    }

    /// <summary>按配件统计绑定数量（partid → 绑定数），配件列表"绑定数"列用</summary>
    public async Task<Dictionary<long, int>> GetBindingCountsAsync()
    {
        await EnsureTableAsync();
        using var db = await CreateConnectionAsync();
        var rows = await db.QueryAsync<(long Partid, int Cnt)>(
            $"SELECT CAST(partid AS bigint) AS Item1, COUNT(*) AS Item2 FROM {TableName} GROUP BY partid");
        return rows.ToDictionary(r => r.Partid, r => r.Cnt);
    }

    /// <summary>
    /// 新增绑定。返回错误消息（null 表示成功）；
    /// 重复编号检测：同一内部编号全库仅允许绑定一次，重复时提示已绑定的配件名称。
    /// </summary>
    public async Task<string?> AddAsync(long partid, string factoryNo, string? factoryName)
    {
        await EnsureTableAsync();
        var no = factoryNo.Trim();
        using var db = await CreateConnectionAsync();
        var existingName = await db.ExecuteScalarAsync<string?>(
            $@"SELECT p.name FROM {TableName} f
               JOIN part_data p ON p.partid = f.partid
               WHERE f.factory_no = @No",
            new { No = no });
        if (existingName != null)
            return $"内部编号 {no} 已绑定到配件「{existingName}」，不能重复绑定";

        try
        {
            await db.ExecuteAsync(
                $"INSERT INTO {TableName} (partid, factory_no, factory_name, create_time) VALUES (@Partid, @No, @Name, GETDATE())",
                new { Partid = partid, No = no, Name = factoryName?.Trim() });
            return null;
        }
        catch (Exception ex)
        {
            // 唯一索引兜底：并发场景下重复插入失败
            Serilog.Log.Warning(ex, "绑定工厂内部编号失败 factory_no={FactoryNo} partid={Partid}", no, partid);
            return $"内部编号 {no} 绑定失败，可能已被其他配件占用";
        }
    }

    /// <summary>删除绑定</summary>
    public async Task<int> DeleteAsync(long id)
    {
        await EnsureTableAsync();
        using var db = await CreateConnectionAsync();
        return await db.ExecuteAsync(
            $"DELETE FROM {TableName} WHERE id = @Id", new { Id = id });
    }
}
