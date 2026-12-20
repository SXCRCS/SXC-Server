using Kean.Domain.Shared;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Device.CommandHandlers
{
    /// <summary>
    /// 旧人工入口转调内核（迁移方案 E-4）：车辆由内核以 Active 管理时，旧处理器不再直接写 rms_vehicles / rms_tasks，
    /// 而是经 Domain.Shared.IKernelManualPort 转成内核人工命令；"人工修改步骤 / 人工完成 / 手动重发"直接拒绝（用户 2026-12-09 确认）。
    /// 旧处理器只认 Shared 端口，不依赖内核的具体类型。
    /// </summary>
    internal static class KernelManualRoute
    {
        /// <summary>旧界面入口没有操作员信息，统一记为该值（写入 wcs_user_op）</summary>
        public const string Operator = "legacy-ui";

        /// <summary>转调内核人工命令，返回内核给出的说明；未执行时经命令总线把原因通知前端</summary>
        public static async Task<string> ExecuteOrNotify(IKernelManualPort port, ICommandBus bus, string action, int? vehicle, string cell,
            string reason, string property, object attempted, CancellationToken cancellationToken)
        {
            var (done, message) = await port.Execute(action, vehicle, cell, reason, Operator);
            if (!done)
            {
                await bus.Notify(property, ErrorEnum.内核人工命令未执行, $"{attempted}：{message}", cancellationToken: cancellationToken);
            }
            return message;
        }

        /// <summary>内核管理的车不支持该旧人工操作</summary>
        public static Task Reject(ICommandBus bus, string property, object attempted, CancellationToken cancellationToken) =>
            bus.Notify(property, ErrorEnum.内核管理车辆不支持该人工操作, attempted, cancellationToken: cancellationToken);
    }
}
