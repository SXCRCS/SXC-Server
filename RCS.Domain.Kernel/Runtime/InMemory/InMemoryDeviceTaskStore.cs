// shk：迁自 kernel-demo Scheduling.Adapters/DeviceTasks.cs（第 53-67 行）（693e0a4），命名空间改为 Kean.Domain.Kernel.Runtime，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】
namespace Kean.Domain.Kernel.Runtime;

/// <summary>yzc: 段许可更新：内存版设备任务存储（单线程使用，与仿真同线程）</summary>
// shk：线 D：车辆网关每车一个邮箱线程，多车会并发写同一个存储；SortedDictionary 并发写会损坏（实测偶发空引用 / 内存耗尽），
// shk：所以全部操作加锁（单线程仿真照常，只多一次无竞争加锁）。生产用数据库实现 DeviceTaskRepository，不受影响【迁移方案§2.3.11】
public sealed class InMemoryDeviceTaskStore : IDeviceTaskStore {
    private readonly SortedDictionary<long, DeviceTask> _tasks = new();
    private readonly object _gate = new();

    public Task SaveAsync(DeviceTask task) { lock (_gate) _tasks[task.TaskId] = task; return Task.CompletedTask; }

    public Task<IReadOnlyList<DeviceTask>> LoadByVehicleAsync(int rmsId) {
        lock (_gate) return Task.FromResult<IReadOnlyList<DeviceTask>>(_tasks.Values.Where(t => t.RmsId == rmsId).ToList());
    }

    public Task<IReadOnlyList<DeviceTask>> LoadActiveAsync() {
        lock (_gate) return Task.FromResult<IReadOnlyList<DeviceTask>>(_tasks.Values.Where(t => t.IsActive).ToList());   // shk：线 D：活动 = Sent / Accepted / Unknown（原只有 Sent，仿真不会产生后两种，行为不变）【迁移方案§2.3.11 D-3】
    }

    public Task ClearAsync() { lock (_gate) _tasks.Clear(); return Task.CompletedTask; }
}
