using Kean.Domain.Device.Models;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Kean.Domain.Device.Drivers
{
    /// <summary>
    /// shk：需要知道"上一站"的驱动（可选接口）。
    /// 旧的 IDriver.GenerateInstructions 只给当前设备和下一站，穿梭车取货要知道货从哪台输送机来，
    /// 所以拆分路径时，若驱动实现了本接口，AutoGenerateCommandHandler 会把路径上的上一台设备一起传进来。
    /// 不实现本接口的驱动行为不变。
    /// </summary>
    public interface IBackwardAwareDriver
    {
        /// <summary>
        /// 生成指令
        /// </summary>
        /// <param name="device">当前设备（Key 同旧接口：任务起点坐标/设备号）</param>
        /// <param name="forward">下一站（Key 同旧接口：任务终点坐标/设备号）</param>
        /// <param name="backward">路径上的上一站设备；当前设备是路径起点时为 null</param>
        /// <returns>指令</returns>
        Task<Instruction[]> GenerateInstructions(KeyValuePair<string, Models.Device> device, KeyValuePair<string, Models.Device> forward, Models.Device backward);
    }
}
