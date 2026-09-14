using Microsoft.Extensions.Logging;
using System;
using System.Collections.Concurrent;

namespace Kean.Domain.Device.States
{
    /// <summary>
    /// KingKUn 1.0 Step8/8.1：车辆热态快照（只读副本，整份替换）。
    /// 写者：AutoReceiveFour 解码后 Publish；调度门控只读，禁止为门控刷车表。
    /// </summary>
    public sealed class VehicleRuntimeSnapshot
    {
        public int DeviceIndex { get; init; }
        /// <summary>ZXY 坐标串，如 01-02-03</summary>
        public string CurrentLocal { get; init; } = "";
        /// <summary>RCS cell_code（若本帧已解析）</summary>
        public string CellCode { get; init; } = "";
        public int MotionStatus { get; init; }
        public int FaultState { get; init; }
        public int HandStatus { get; init; }
        public int BatteryStatus { get; init; }
        public int ChargeStatus { get; init; }
        public int CommandId { get; init; }
        public int CommandState { get; init; }
        public int Tier { get; init; }
        public int TaskFlag { get; init; }
        /// <summary>KingKUn 1.0 Step8.1：电气朝向（0子轨/1母轨）</summary>
        public int TowardX { get; init; }
        public DateTime UpdatedUtc { get; init; }
    }

    /// <summary>
    /// KingKUn 1.0 Step8/8.1：进程内车辆热态 Store（单例）。
    /// 【旧】调度靠 CGetInfo + 频繁读/写 rms_vehicles 判断能否发车。
    /// 【新】Receive 单写者 Publish；Schedule 读 TryGetFresh；DB 车表仅作镜像落盘。
    /// </summary>
    public sealed class VehicleRuntimeStore(ILogger<VehicleRuntimeStore> logger)
    {
        // 与 Handler 开关同步；也可单独关
        public static bool Enabled = true;
        // 超过 TTL 视为陈旧，门控回退 CGetInfo / 库
        public static double TtlSeconds = 5;
        // KingKUn 1.0 Step8.1：陈旧日志冷却，避免调度每拍刷屏
        public static double StaleLogCoolingSeconds = 10;

        private readonly ConcurrentDictionary<int, VehicleRuntimeSnapshot> _byDevice = new();
        private readonly ConcurrentDictionary<int, DateTime> _staleLogUtc = new();

        public void Publish(VehicleRuntimeSnapshot snapshot)
        {
            if (snapshot == null || snapshot.DeviceIndex <= 0)
            {
                return;
            }

            _byDevice[snapshot.DeviceIndex] = snapshot;
        }

        /// <summary>
        /// 取快照；fresh=true 表示在 TTL 内。
        /// </summary>
        public bool TryGet(int deviceIndex, out VehicleRuntimeSnapshot snapshot, out bool fresh)
        {
            snapshot = null;
            fresh = false;
            if (!_byDevice.TryGetValue(deviceIndex, out var hit) || hit == null)
            {
                return false;
            }

            snapshot = hit;
            fresh = (DateTime.UtcNow - hit.UpdatedUtc).TotalSeconds <= TtlSeconds;
            return true;
        }

        /// <summary>
        /// 仅当 Enabled 且新鲜时返回 true。
        /// </summary>
        public bool TryGetFresh(int deviceIndex, out VehicleRuntimeSnapshot snapshot)
        {
            snapshot = null;
            if (!Enabled)
            {
                return false;
            }

            if (!TryGet(deviceIndex, out var hit, out var fresh) || !fresh)
            {
                if (hit != null)
                {
                    LogStaleOnce(deviceIndex, hit);
                }
                return false;
            }

            snapshot = hit;
            return true;
        }

        /// <summary>
        /// KingKUn 1.0 Step8.1：解析运动状态——优先热快照，否则回退 fallbackMotion。
        /// </summary>
        public int ResolveMotionStatus(int deviceIndex, int fallbackMotion)
        {
            if (TryGetFresh(deviceIndex, out var snap))
            {
                return snap.MotionStatus;
            }

            return fallbackMotion;
        }

        /// <summary>
        /// KingKUn 1.0 Step8.1：解析故障态——0 故障 / 1 正常。
        /// </summary>
        public int ResolveFaultState(int deviceIndex, int fallbackFault)
        {
            if (TryGetFresh(deviceIndex, out var snap))
            {
                return snap.FaultState;
            }

            return fallbackFault;
        }

        private void LogStaleOnce(int deviceIndex, VehicleRuntimeSnapshot hit)
        {
            var now = DateTime.UtcNow;
            if (_staleLogUtc.TryGetValue(deviceIndex, out var last)
                && (now - last).TotalSeconds < StaleLogCoolingSeconds)
            {
                return;
            }

            _staleLogUtc[deviceIndex] = now;
            logger.LogInformation(
                1,
                "[RMS-RECV][KingKUn1.0][Step8.1] VehicleRuntime stale device={0} ageSec={1:F1}",
                deviceIndex,
                (now - hit.UpdatedUtc).TotalSeconds);
        }
    }
}
