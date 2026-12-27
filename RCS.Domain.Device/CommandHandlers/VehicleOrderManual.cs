using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Microsoft.Extensions.Logging;
using System.Threading.Tasks;

namespace Kean.Domain.Device.CommandHandlers
{
    /// <summary>
    /// 人工完成 / 取消设备指令时，把对应的四向车单标成结束
    /// </summary>
    internal static class VehicleOrderManual
    {
        /// <summary>
        /// 取消标 900；完成时没车的（排队中、已解绑）标 901，由内核作废作业并归档删行，否则指令没了车还会去做，有车的旧单标 999。标好再清车锁。
        /// remark = 谁操作的，和状态一起写，归档时带进历史。
        /// 返回 false = 这张单刚刚已经结束（正在取消或完成），没有改，调用方要拒绝；没有四向车单的算改好了
        /// </summary>
        public static async Task<bool> EndAsync(IRMSTaskRepository orders, ICellCommonRepository cells, ILogger logger, RMSTasks order, bool complete, string remark)
        {
            if (order == null)
            {
                return true;
            }
            if (!await orders.updateRmsStatusBayHand(order.Task_no, !complete ? 900 : order.Rms_Id != 0 ? 999 : 901, remark))
            {
                return false;
            }
            if (order.Rms_Id != 0)
            {
                await cells.UpdateRunStatusRms(order.Rms_Id);
                logger.LogInformation(DomainParameter.LogEventId, "人工{Action}时清除车 {Rms} 的锁定，任务号 {TaskNo}。", complete ? "完成" : "取消", order.Rms_Id, order.Task_no);
            }
            return true;
        }
    }
}
