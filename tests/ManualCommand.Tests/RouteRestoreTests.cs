using System.Reflection;
using Kean.Domain;
using Kean.Domain.Device.CommandHandlers;
using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Connections;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;

/// <summary>启停设备时连带处理哪些路径。人工单独停用的由仓储 RestoreRoutes 的条件排除</summary>
static class RouteRestoreTests
{
    public static async Task Run(Action<bool, string> check)
    {
        var device = new Device { Id = "12010", Routes = [1, 2, 3], Parameter = new JObject() };
        var other = new Device { Id = "11001", Routes = [3, 4], Enabled = false };

        var enable = await Handle(device, [other], enabled: true);
        check(enable is ["EnableDevice", "RestoreRoutes 1,2 yzc 12010"], "启用设备只走恢复，另一端仍停用的路径不恢复：" + string.Join(" | ", enable));

        var disable = await Handle(device, [other], enabled: false);
        check(disable is ["DisableDevice", "DisableRoutes 1,2,3 device yzc 12010"], "停用设备连带停用全部相关路径：" + string.Join(" | ", disable));
    }

    private static async Task<List<string>> Handle(Device device, Device[] disabled, bool enabled)
    {
        var calls = new List<string>();
        var repository = Fake<IDeviceRepository>((method, args) =>
        {
            switch (method.Name)
            {
                case "GetDevice": return Task.FromResult(device);
                case "GetDevices": return Task.FromResult<IEnumerable<Device>>(disabled);
                case "EnableDevice" or "DisableDevice": calls.Add(method.Name); break;
                default: calls.Add(method.Name + " " + string.Join(" ", args.Select(a => a is int[] ids ? string.Join(",", ids) : a))); break;
            }
            return Task.CompletedTask;
        });
        var handler = new ManualEnableCommandHandler(NullLogger<ManualEnableCommandHandler>.Instance,
            Fake<IServiceProvider>((_, _) => null), Fake<ICommandBus>((_, _) => Task.CompletedTask), repository, Fake<ISocketConnection>((_, _) => Task.CompletedTask), Fake<Kean.Domain.Shared.IKernelManualPort>((_, _) => false));
        var command = new ManualEnableCommand { Device = device.Id, Enabled = enabled, Operator = "yzc" };
        // 正常由命令总线在分发前校验，方法是内部的
        typeof(CommandValidator<ManualEnableCommand>).GetMethod("Validate", BindingFlags.Instance | BindingFlags.NonPublic, [])!.Invoke(command, null);
        // 路径处理完后会去读下位机，这里没有设备连接，到那一步为止
        try { await handler.Handle(command, default); }
        catch (Exception) when (calls.Count == 2) { }
        return calls;
    }

    private static T Fake<T>(Func<MethodInfo, object?[], object?> answer) where T : class
    {
        var proxy = DispatchProxy.Create<T, Proxy>();
        ((Proxy)(object)proxy).Answer = answer;
        return proxy;
    }

    public class Proxy : DispatchProxy
    {
        public Func<MethodInfo, object?[], object?> Answer = null!;
        protected override object? Invoke(MethodInfo? method, object?[]? args) => Answer(method!, args ?? []);
    }
}
