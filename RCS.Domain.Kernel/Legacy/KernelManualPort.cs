using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel.Strategies.Execution;
using Kean.Domain.Kernel.Strategies.Snapshot;
// 迁移期旧系统桥接（防腐层）：只为对接旧表 / 旧作业 / 旧人工入口而存在；旧系统下线后整个 Legacy 目录删除（2026-12-09 DDD 重构集中到此）
using Kean.Domain.Kernel.Commands;
using Kean.Domain.Shared;

namespace Kean.Domain.Kernel.Legacy
{
    /// <summary>
    /// shk：旧人工入口转调内核的实现（Domain.Shared.IKernelManualPort）：判断 Active 与"车是否由内核管理"，执行经命令总线发 KernelManualCommand（与新控制器同一条路，同样写 wcs_user_op）；
    /// shk：作用逻辑：旧处理器只认 Shared 接口，Active 时把与内核冲突的旧写库路径（rms_vehicles.auto、手动建 rms_tasks）换成内核人工命令【迁移方案§2.3.12 E-4】
    /// </summary>
    public sealed class KernelManualPort(KernelHost host, IScopeFactory<ICommandBus> commandBusFactory) : IKernelManualPort
    {
        /*
         * 实现 Kean.Domain.Shared.IKernelManualPort.IsActive 属性
         */
        public bool IsActive => host.IsActive;

        public bool IsRunning => host.Session != null;

        /*
         * 实现 Kean.Domain.Shared.IKernelManualPort.Manages 方法
         */
        public bool Manages(int vehicle) => host.Session is { Mode: KernelMode.Active } s && s.Link.DeviceNos.ContainsKey(vehicle);

        /*
         * 实现 Kean.Domain.Shared.IKernelManualPort.Execute 方法
         */
        public async Task<(bool Done, string Message)> Execute(string action, int? vehicle, string cell, string reason, string operatorId)
        {
            if (!Enum.TryParse<KernelManualAction>(action, true, out var a)) return (false, $"不支持的内核人工动作 {action}");
            var command = new KernelManualCommand { Action = a, Vehicle = vehicle, Cell = cell, Reason = reason, Operator = operatorId };
            using var scope = commandBusFactory.Create();
            await scope.Service.Execute(command).ConfigureAwait(false);
            return (command.Done, command.Message ?? "");
        }

        /*
         * 实现 Kean.Domain.Shared.IKernelManualPort.MoveToLayer 方法（shk 2026-12-18：手动换层开关关，系统选停车格）
         */
        public async Task<(bool Done, string Message)> MoveToLayer(int vehicle, int layer, string reason, string operatorId)
        {
            var command = new KernelManualCommand { Action = KernelManualAction.MoveToLayer, Vehicle = vehicle, Layer = layer, Reason = reason, Operator = operatorId };
            using var scope = commandBusFactory.Create();
            await scope.Service.Execute(command).ConfigureAwait(false);
            return (command.Done, command.Message ?? "");
        }

        /*
         * 实现 Kean.Domain.Shared.IKernelManualPort.EndLiftChange 方法
         * shk：只在 Active 时可用：车是否停稳、是否在轿厢里由车辆网关（本车执行器）判断
         */
        public Task<(bool Done, string Message)> EndLiftChange(int vehicle, int liftId) =>
            host.Session is { Mode: KernelMode.Active } s
                ? s.Gateway.EndLiftAsync(vehicle, liftId)
                : Task.FromResult((false, "内核没有以 Active 运行，无法确认车已停稳，不能删除 / 完成换层任务"));
    }
}
