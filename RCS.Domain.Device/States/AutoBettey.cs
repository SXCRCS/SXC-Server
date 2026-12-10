using Kean.Domain.Device.Connections;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Domain.Shared;
using Newtonsoft.Json.Linq;
using System;
using System.Threading.Tasks;

namespace Kean.Domain.Device.States
{
    /// <summary>
    /// 充电任务写入辅助（保留给 OPC 充电结束回告与人工跨层充电任务入口；旧自动充电调度逻辑已移除）
    /// </summary>
    public class AutoBettey(
        CommonOption com,
        IInterfaceService interfaceService,
        IRMSTaskRepository rMSTaskRepository,
        ICellCommonRepository cellCommonRepository,
        ISocketConnection socketConnection
    )
    {
        /// <summary>
        /// 返回当前位置是不是充电位置
        /// </summary>
        public bool CellIsBatteyLocat(string CellCode)
        {
            var stationStr = com.GetDictValue("AllChargingPositions") ?? "none";
            return stationStr.Contains(CellCode);
        }

        /// <summary>
        /// 写入充电任务（task_kind == 99 时锁定充电位置并推送前端）
        /// </summary>
        public async Task<bool> CreateBetteyTaskAsync(RMSTasks rMSTasks)
        {
            if (rMSTasks.task_kind == 99)
            {
                var kkk = await cellCommonRepository.UpdateAsyncCellStatus(rMSTasks.End_Cell, 1, 1);
                if (kkk)
                {
                    await socketConnection.Broadcast(rMSTasks.End_Cell, new JObject() { ["loaded"] = 1, ["state"] = "offline" });
                }
            }

            return await rMSTaskRepository.RMSInsertNewTask(rMSTasks);
        }

        /// <summary>
        /// 跨层任务生成
        /// </summary>
        public async Task CreateCrossBetteyTaskAsync(RMSTasks rMSTasks)
        {
            var count = await interfaceService.SyncOutput("WMS", "Cross", null, null, rMSTasks.Rms_Id);
            if (Convert.ToInt32(count) == 0)
            {
                var strAllCharingStation = com.GetDictValue("AllChargingPositions");
                if (strAllCharingStation.Contains(rMSTasks.End_Cell))
                {
                    await cellCommonRepository.UpdateAsyncCellStatus(rMSTasks.End_Cell, 1, 1);
                }

                var parameter = new JObject
                {
                    ["id"] = rMSTasks.task_kind,
                    ["Device"] = rMSTasks.Rms_Id,
                    ["barcode"] = rMSTasks.pallet_barcode,
                    ["startCell"] = rMSTasks.Start_cell,
                    ["endCell"] = rMSTasks.End_Cell,
                    ["Timestamp"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                    ["Warehouse"] = 1
                };

                _ = await interfaceService.SyncOutput("WMS", "InsertCross", null, null, parameter) as JObject;
            }
        }
    }
}
