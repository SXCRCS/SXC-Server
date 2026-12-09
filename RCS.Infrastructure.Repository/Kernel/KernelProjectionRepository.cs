using Dapper;
using Kean.Domain.Device.Connections;
using Kean.Domain.Kernel;
using Kean.Domain.Kernel.Repositories;
using Kean.Infrastructure.Database.Repository.Default;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Kean.Infrastructure.Repository.Kernel
{
    /// <summary>
    /// shk：内核投影输出（IKernelProjectionSink，线 E-4）：一个事务里写
    /// shk：① rms_vehicles 内核车的 8 列（与旧 updateRmsvehicleTable 同一组列；只更新不新建，real_cell 取 WCS_CELL.cell_code_rms；电量未知不覆盖）；
    /// shk：② Active：WCS_CELL.run_status_rms 锁格（先清本车离开的格、再锁本车占用格，只动本车车号与空闲格，每改一格同步换 GuidNew，旧锁格乐观锁不失配）；
    /// shk：③ Active：vehicle_occupancy 按车整体替换（来源 exec，版本 = 内核快照版本）；
    /// shk：提交后按旧格式推前端（MonitorSocketConnection：key = 车号，{loaded, state, error, instruction}），推送失败不影响写库【迁移方案§2.3.12 E-4】
    /// </summary>
    public sealed class KernelProjectionRepository(IServiceScopeFactory scopes, KernelOptions options) : IKernelProjectionSink
    {
        private readonly int _timeoutSec = Math.Max(1, (options.StoreTimeoutMs + 999) / 1000);
        private const string NewGuidSql = "REPLACE(CONVERT(VARCHAR(36), NEWID()), '-', '')";

        /*
         * 实现 Kean.Domain.Kernel.Repositories.IKernelProjectionSink.WriteAsync 方法
         */
        public async Task<ProjectionWriteResult> WriteAsync(ProjectionBatch batch)
        {
            var missing = new List<int>();
            int conflicts = 0;
            using (var scope = scopes.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<IDefaultDb>();
                try
                {
                    var cn = db.Context.Connection;
                    var tx = db.Context.Transaction;
                    foreach (var v in batch.Vehicles)
                    {
                        int n = await cn.ExecuteAsync(new CommandDefinition(@"UPDATE dbo.rms_vehicles SET
                                current_cell = @cell,
                                real_cell = ISNULL((SELECT TOP 1 c.cell_code_rms FROM dbo.WCS_CELL c WHERE c.cell_code = @cell), real_cell),
                                current_layer = @layer, battey = ISNULL(@battery, battey), batteing = @charging, rms_status = @status,
                                task_no = @task, hand_status = @hand, update_time = GETDATE()
                            WHERE rms_id = @rms",
                            new { rms = v.RmsId, cell = v.CellCode, layer = v.Layer, battery = v.Battery, charging = v.Charging ? 1 : 0, status = v.RmsStatus, task = v.TaskNo, hand = v.HandStatus },
                            tx, _timeoutSec)).ConfigureAwait(false);
                        if (n == 0) missing.Add(v.RmsId);
                    }
                    if (batch.WriteCellLocks)
                    {
                        // shk：先清后锁：同一批里 A 车离开、B 车进入的格不会被 A 的旧锁挡住
                        foreach (var v in batch.Vehicles)
                        {
                            string notIn = v.OccupiedCodes.Count > 0 ? " AND cell_code NOT IN @codes" : "";
                            await cn.ExecuteAsync(new CommandDefinition(
                                $"UPDATE dbo.WCS_CELL SET run_status_rms = 0, GuidNew = {NewGuidSql} WHERE run_status_rms = @rms{notIn}",
                                new { rms = v.RmsId, codes = v.OccupiedCodes }, tx, _timeoutSec)).ConfigureAwait(false);
                        }
                        foreach (var v in batch.Vehicles.Where(v => v.OccupiedCodes.Count > 0))
                        {
                            await cn.ExecuteAsync(new CommandDefinition(
                                $"UPDATE dbo.WCS_CELL SET run_status_rms = @rms, GuidNew = {NewGuidSql} WHERE cell_code IN @codes AND ISNULL(run_status_rms, 0) = 0",
                                new { rms = v.RmsId, codes = v.OccupiedCodes }, tx, _timeoutSec)).ConfigureAwait(false);
                            conflicts += await cn.ExecuteScalarAsync<int>(new CommandDefinition(
                                "SELECT COUNT(*) FROM dbo.WCS_CELL WHERE cell_code IN @codes AND ISNULL(run_status_rms, 0) NOT IN (0, @rms)",
                                new { rms = v.RmsId, codes = v.OccupiedCodes }, tx, _timeoutSec)).ConfigureAwait(false);
                        }
                    }
                    if (batch.WriteOccupancy)
                    {
                        var now = DateTime.UtcNow;
                        foreach (var v in batch.Vehicles)
                        {
                            await cn.ExecuteAsync(new CommandDefinition(
                                "DELETE FROM dbo.vehicle_occupancy WHERE site_id = @s AND owner_rms = @rms AND source = 'exec'",
                                new { s = batch.SiteId, rms = v.RmsId }, tx, _timeoutSec)).ConfigureAwait(false);
                            if (v.Occupied.Count == 0) continue;
                            await cn.ExecuteAsync(new CommandDefinition(@"INSERT INTO dbo.vehicle_occupancy
                                    (site_id, build_id, layer, cell_idx, owner_rms, source, source_ref, source_version, projected_at_utc)
                                VALUES (@s, @b, @layer, @cell, @rms, 'exec', @ref, @ver, @at)",
                                v.Occupied.Distinct().Select(o => new { s = batch.SiteId, b = batch.BuildId, layer = o.Layer, cell = o.Local, rms = v.RmsId, @ref = v.SourceRef, ver = batch.SourceVersion, at = now }).ToList(),
                                tx, _timeoutSec)).ConfigureAwait(false);
                        }
                    }
                    db.Save();
                }
                catch
                {
                    db.Flush();
                    throw;
                }
                // shk：推前端（提交之后；没有前端连接或推送失败都不影响投影）
                if (scope.ServiceProvider.GetService<ISocketConnection>() is { } socket)
                {
                    foreach (var v in batch.Vehicles)
                    {
                        try
                        {
                            await socket.Broadcast(v.RmsId.ToString(), new JObject
                            {
                                ["loaded"] = v.Loaded ? 1 : 0, ["state"] = v.FrontState, ["error"] = 0, ["instruction"] = v.TaskNo,
                            }).ConfigureAwait(false);
                        }
                        catch { }
                    }
                }
            }
            return new ProjectionWriteResult(missing, conflicts);
        }
    }
}
