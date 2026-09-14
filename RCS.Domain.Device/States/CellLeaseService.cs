using Kean.Domain.Device.Repositories;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Kean.Domain.Device.States
{
    /// <summary>
    /// KingKUn 1.0 Step8/8.1：占格统一入口。
    /// 【旧】Receive 按路径前缀顺序解锁；Schedule 按 willLock 数组顺序加锁 → 同批 cell 行锁顺序交叉 → 1205。
    /// 【新】加锁/解锁前强制 cell_code 升序，同一进程内收口写 WCS_CELL.run_status_rms。
    /// Step8.1：解锁/加锁开关拆开，避免 Receive/Schedule 互相覆盖静态标志。
    /// </summary>
    public sealed class CellLeaseService(
        ILogger<CellLeaseService> logger,
        ICellCommonRepository cellCommonRepository,
        GuidS guidS)
    {
        // KingKUn 1.0 Step8.1：拆开开关（旧 UseSortedCellLease 仍同步两者，兼容）
        public static bool UseSortedUnlock = true;
        public static bool UseSortedLock = true;

        /// <summary>兼容旧代码读写；设置时同步 Unlock+Lock。</summary>
        public static bool UseSortedCellLease
        {
            get => UseSortedUnlock && UseSortedLock;
            set
            {
                UseSortedUnlock = value;
                UseSortedLock = value;
            }
        }

        /// <summary>
        /// 按 cell_code 升序解锁。alreadyReleased 内的点跳过（对齐原 CheackLocked 去重）。
        /// 返回成功解锁的 cell 列表（供调用方回写内存去重）。
        /// </summary>
        public async Task<IReadOnlyList<string>> UnlockCellsSortedAsync(
            int deviceNo,
            IEnumerable<string> cells,
            ISet<string> alreadyReleased,
            int commandState)
        {
            var ordered = NormalizeAndSort(cells);
            var released = new List<string>();
            if (ordered.Count == 0)
            {
                return released;
            }

            logger.LogInformation(
                1,
                "[RMS-RECV][KingKUn1.0][Step8.1] UnlockSorted device={0} count={1} state={2}",
                deviceNo,
                ordered.Count,
                commandState);

            foreach (var currentCell in ordered)
            {
                if (alreadyReleased != null && alreadyReleased.Contains(currentCell))
                {
                    continue;
                }

                var guidK = await cellCommonRepository.GetGuid(currentCell, deviceNo);
                if (string.IsNullOrEmpty(guidK))
                {
                    logger.LogInformation(
                        1,
                        "[RMS-RECV][KingKUn1.0][Step8.1] Unlock skip guidNull cell={0} device={1}",
                        currentCell,
                        deviceNo);
                    continue;
                }

                var newGuid = guidS.GenerateGuidWithoutHyphens();
                var re = await cellCommonRepository.UpdateRunStatusRms(0, deviceNo, currentCell, guidK, newGuid);
                if (!re)
                {
                    logger.LogInformation(
                        1,
                        "[RMS-RECV][KingKUn1.0][Step8.1] Unlock fail cell={0} device={1}",
                        currentCell,
                        deviceNo);
                    continue;
                }

                // 完成态不累计 CheackLocked（与原 UpdateCellLocked 一致）
                if (commandState != 4)
                {
                    released.Add(currentCell);
                }

                logger.LogInformation(
                    1,
                    "[RMS-RECV][KingKUn1.0][Step8.1] Unlock ok cell={0} device={1}",
                    currentCell,
                    deviceNo);
            }

            return released;
        }

        /// <summary>
        /// 按 cell_code 升序加锁。allowFailIfEquals 为本车当前格时，加锁失败/guid空可容忍（对齐原 Send）。
        /// </summary>
        public async Task<(bool Ok, string FailedCell)> LockCellsSortedAsync(
            int deviceNo,
            IEnumerable<string> cells,
            string allowFailIfEquals)
        {
            var ordered = NormalizeAndSort(cells);
            if (ordered.Count == 0)
            {
                return (false, null);
            }

            logger.LogInformation(
                1,
                "[RMS-SCH][KingKUn1.0][Step8.1] LockSorted device={0} count={1}",
                deviceNo,
                ordered.Count);

            foreach (var currentCell in ordered)
            {
                var isCurrentSoft =
                    !string.IsNullOrEmpty(allowFailIfEquals)
                    && string.Equals(currentCell, allowFailIfEquals, StringComparison.OrdinalIgnoreCase);

                var guidK = await cellCommonRepository.GetGuid(currentCell, deviceNo);
                if (string.IsNullOrEmpty(guidK))
                {
                    // KingKUn 1.0 Step8.1：当前格 guid 空软失败（旧逻辑遇任意 guid 空直接 return；当前格可继续）
                    if (isCurrentSoft)
                    {
                        logger.LogInformation(
                            1,
                            "[RMS-SCH][KingKUn1.0][Step8.1] Lock soft-fail guidNull current cell={0} device={1}",
                            currentCell,
                            deviceNo);
                        continue;
                    }

                    return (false, currentCell);
                }

                var newGuid = guidS.GenerateGuidWithoutHyphens();
                var re = await cellCommonRepository.LockedRunStatusRmsUpdate(currentCell, guidK, deviceNo, newGuid);
                if (!re)
                {
                    if (isCurrentSoft)
                    {
                        logger.LogInformation(
                            1,
                            "[RMS-SCH][KingKUn1.0][Step8.1] Lock soft-fail current cell={0} device={1}",
                            currentCell,
                            deviceNo);
                        continue;
                    }

                    logger.LogInformation(
                        1,
                        "[RMS-SCH][KingKUn1.0][Step8.1] Lock fail cell={0} device={1}",
                        currentCell,
                        deviceNo);
                    return (false, currentCell);
                }

                logger.LogInformation(
                    1,
                    "[RMS-SCH][KingKUn1.0][Step8.1] Lock ok cell={0} device={1}",
                    currentCell,
                    deviceNo);
            }

            return (true, null);
        }

        private static List<string> NormalizeAndSort(IEnumerable<string> cells)
        {
            if (cells == null)
            {
                return new List<string>();
            }

            return cells
                .Where(c => !string.IsNullOrWhiteSpace(c) && c != "-")
                .Select(c => c.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(c => c, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }
}
