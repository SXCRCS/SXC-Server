using Dapper;
using Kean.Domain.Kernel;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Repositories;
using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using static Kean.Infrastructure.Repository.Kernel.KernelStoreMapping;

namespace Kean.Infrastructure.Repository.Kernel
{
    /// <summary>
    /// shk：设备任务存储的数据库实现（IDeviceTaskStore → device_task，线 B）。单行写天然原子；先落库后下发由适配层保证。
    /// shk：线 B 的对照（迁移方案 §2.3.5）：state = Sent / Completed / Cancelled，active = (state = Sent)，同车最多一条 active（筛选唯一索引兜底）；
    /// shk：wire_command_id 在首次插入时取 device_task_seq 序列号（全历史唯一的数字串，2026-12-07 用户确认），之后更新不变；
    /// shk：command_payload_json = 规范化任务内容，payload_hash 为其 SHA-256；
    /// shk：层号取 route_step 对应步的层（任务里只有格号），查不到为 0；adapter_generation 线 D 前为 0【迁移方案§2.3.5】
    /// </summary>
    // shk：同时实现 IMapBoundStore：启动组装发布地图后经接口绑定几何【迁移方案§2.3.12 E-1】
    public sealed class DeviceTaskRepository(IServiceScopeFactory scopes, KernelOptions options) : IDeviceTaskStore, IMapBoundStore
    {
        /// <summary>shk：当前地图（多层几何）；null = 单层恒等换算，层号取 route_step 对应步的层【迁移方案§2.3.10】</summary>
        public Kean.Domain.Kernel.Models.SiteMap Map { get; set; }

        /// <summary>shk：绑定地图（IMapBoundStore）；设备任务只用几何，版本号不落本表【迁移方案§2.3.12 E-1】</summary>
        public void BindMap(Kean.Domain.Kernel.Models.SiteMap map, long buildId, long configVersion) => Map = map;

        private readonly string _site = options.SiteId;
        private readonly int _timeoutSec = Math.Max(1, (options.StoreTimeoutMs + 999) / 1000);

        private async Task<T> Tx<T>(Func<System.Data.IDbConnection, System.Data.IDbTransaction, Task<T>> body)
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<IDefaultDb>();
            try
            {
                var ctx = db.Context;
                var r = await body(ctx.Connection, ctx.Transaction).ConfigureAwait(false);
                db.Save();
                return r;
            }
            catch
            {
                db.Flush();
                throw;
            }
        }

        /// <summary>shk：按 task_id 插入或更新（版本加一）【v0.4 §6.2】</summary>
        public Task SaveAsync(DeviceTask t) => Tx(async (cn, tx) =>
        {
            var now = DateTime.UtcNow;
            string payload = JsonSerializer.Serialize(new
            {
                t.TaskId, t.RmsId, t.RouteId, t.Seq, Kind = t.Kind.ToString(), t.FromStep, t.ToStep, t.FromCell, t.ToCell, Axis = t.Axis.ToString(),
                t.WireTaskNo, Frame = t.Payload,   // shk：线 D：协议任务号与下发整帧（十六进制）；Wait 等不发车的任务为 null【迁移方案§2.3.11 D-3】
            });
            // shk：线 D：有下发帧时 payload_hash = 帧字节的 SHA-256（与车上收到的内容一一对应，便于核对重发是否同帧）；没有帧仍为规范化 JSON 的 SHA-256【迁移方案§2.3.11 第五节】
            byte[] hash = t.Payload is { Length: > 0 } hex ? System.Security.Cryptography.SHA256.HashData(Convert.FromHexString(hex)) : Sha256(payload);
            var p = new
            {
                task_id = t.TaskId, site_id = _site, rms_id = t.RmsId, route_id = t.RouteId, seq = t.Seq, kind = t.Kind.ToString(),
                from_step = t.FromStep, to_step = t.ToStep,
                from_cell_idx = Map?.LocalOf(t.FromCell) ?? t.FromCell, to_cell_idx = Map?.LocalOf(t.ToCell) ?? t.ToCell,   // shk：多层：存本层格号【迁移方案§2.3.10】
                mfl = Map?.LayerOf(t.FromCell), mtl = Map?.LayerOf(t.ToCell), axis = (byte)t.Axis,
                state = t.Status.ToString(), active = t.IsActive,   // shk：线 D：活动 = Sent / Accepted / Unknown【迁移方案§2.3.11 D-3】
                command_payload_json = payload, payload_hash = hash, created_at_utc = t.CreatedUtc, finished_at_utc = t.FinishedUtc, now,
            };
            await cn.ExecuteAsync(new CommandDefinition(@"
                DECLARE @fl INT = ISNULL(@mfl, ISNULL((SELECT layer FROM dbo.route_step WHERE site_id = @site_id AND route_id = @route_id AND step = @from_step), 0));
                DECLARE @tl INT = ISNULL(@mtl, ISNULL((SELECT layer FROM dbo.route_step WHERE site_id = @site_id AND route_id = @route_id AND step = @to_step), @fl));
                IF EXISTS (SELECT 1 FROM dbo.device_task WITH (UPDLOCK, ROWLOCK) WHERE task_id = @task_id)
                    UPDATE dbo.device_task SET rms_id = @rms_id, route_id = @route_id, seq = @seq, kind = @kind, from_step = @from_step, to_step = @to_step,
                        from_layer = @fl, from_cell_idx = @from_cell_idx, to_layer = @tl, to_cell_idx = @to_cell_idx, axis = @axis, state = @state, active = @active,
                        command_payload_json = @command_payload_json, payload_hash = @payload_hash,
                        finished_at_utc = @finished_at_utc, version = version + 1, updated_at_utc = @now
                    WHERE task_id = @task_id;   -- shk：命令号首次分配后不变（同一任务重发沿用同一个号）
                ELSE
                BEGIN
                    -- shk：首次插入从持久序列取命令号（进程重启、记录删净都不回退）【迁移方案§2.3.5】
                    DECLARE @n BIGINT;
                    SET @n = NEXT VALUE FOR dbo.device_task_seq;
                    DECLARE @wire VARCHAR(128) = CAST(@n AS VARCHAR(128));
                    INSERT INTO dbo.device_task (task_id, site_id, rms_id, route_id, seq, kind, from_step, to_step, from_layer, from_cell_idx, to_layer, to_cell_idx,
                        axis, state, active, wire_command_id, command_payload_json, payload_hash, adapter_generation, created_at_utc, finished_at_utc, version, updated_at_utc)
                    VALUES (@task_id, @site_id, @rms_id, @route_id, @seq, @kind, @from_step, @to_step, @fl, @from_cell_idx, @tl, @to_cell_idx,
                        @axis, @state, @active, @wire, @command_payload_json, @payload_hash, 0, @created_at_utc, @finished_at_utc, 1, @now);
                END",
                Args(p), tx, _timeoutSec)).ConfigureAwait(false);
            return true;
        });

        public Task<IReadOnlyList<DeviceTask>> LoadByVehicleAsync(int rmsId) => Tx(async (cn, tx) =>
            (IReadOnlyList<DeviceTask>)(await cn.QueryAsync<device_task>(new CommandDefinition(
                "SELECT * FROM dbo.device_task WHERE site_id = @s AND rms_id = @r ORDER BY task_id", new { s = _site, r = rmsId }, tx, _timeoutSec)).ConfigureAwait(false))
            .Select(FromRow).ToList());

        public Task<IReadOnlyList<DeviceTask>> LoadActiveAsync() => Tx(async (cn, tx) =>
            (IReadOnlyList<DeviceTask>)(await cn.QueryAsync<device_task>(new CommandDefinition(
                "SELECT * FROM dbo.device_task WHERE site_id = @s AND active = 1 ORDER BY task_id", new { s = _site }, tx, _timeoutSec)).ConfigureAwait(false))
            .Select(FromRow).ToList());

        /// <summary>shk：清空本场地的设备任务（仿真 Reset 用；生产不调）</summary>
        public Task ClearAsync() => Tx(async (cn, tx) =>
        {
            await cn.ExecuteAsync(new CommandDefinition("DELETE FROM dbo.device_task WHERE site_id = @s", new { s = _site }, tx, _timeoutSec)).ConfigureAwait(false);
            return true;
        });

        // shk：多层：(层, 本层格号) → 全局格号【迁移方案§2.3.10】
        private DeviceTask FromRow(device_task x)
        {
            // shk：线 D：协议任务号与下发帧从 command_payload_json 取回（线 B 写的旧行没有这两项，为 null）【迁移方案§2.3.11 D-3】
            int? wire = null; string frame = null;
            if (!string.IsNullOrEmpty(x.command_payload_json))
            {
                using var doc = JsonDocument.Parse(x.command_payload_json);
                if (doc.RootElement.TryGetProperty("WireTaskNo", out var w) && w.ValueKind == JsonValueKind.Number) wire = w.GetInt32();
                if (doc.RootElement.TryGetProperty("Frame", out var f) && f.ValueKind == JsonValueKind.String) frame = f.GetString();
            }
            return new(
                x.task_id, x.rms_id, x.route_id, x.seq, Parse<DeviceTaskKind>(x.kind), x.from_step, x.to_step,
                Map?.GlobalOf(x.from_layer, x.from_cell_idx) ?? x.from_cell_idx, Map?.GlobalOf(x.to_layer, x.to_cell_idx) ?? x.to_cell_idx,
                (TravelAxis)x.axis, Parse<DeviceTaskStatus>(x.state), Utc(x.created_at_utc), Utc(x.finished_at_utc), wire, frame);
        }
    }
}
