// shk：迁自 kernel-demo Scheduling.Strategies/Execution/JobStore.cs（第 62-211 行）（693e0a4），命名空间改为 Kean.Domain.Kernel.Runtime，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】
namespace Kean.Domain.Kernel.Runtime;

public sealed class InMemoryJobStore(string siteId, IReadOnlyDictionary<string, int>? portCapacity = null) : IJobStore
{
    private readonly object _tx = new();
    private readonly Dictionary<string, JobRecord> _jobs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _portCapacity = portCapacity?.ToDictionary(k => k.Key, k => k.Value, StringComparer.Ordinal) ?? new(StringComparer.Ordinal);
    private readonly List<OutboxEvent> _outbox = new();

    public string SiteId { get; } = siteId;

    // yzc: 活动认领 = 已认领且未完成/未回池（含 Closing/ManualRequired：关闭未确认前保留认领）
    public static bool IsActive(JobStatus s) => s is not (JobStatus.New or JobStatus.Completed or JobStatus.Cancelled);

    public static string RequestIdOf(string siteId, string jobId, int segment, long claimVersion) => $"{siteId}:{jobId}:S{segment}:C{claimVersion}";

    public void Add(JobRecord job)
    {
        lock (_tx)
        {
            // shk：存副本而不是调用方的对象引用——原来调用方 Add 之后再改自己手里的对象字段，就绕过了作业库的锁与版本（All / Get 都返回副本，入口却不拷）【迁移方案§5-C-13】
            if (!_jobs.TryAdd(job.JobId, job.Clone())) throw new InvalidOperationException($"yzc: 作业 {job.JobId} 已存在");
        }
    }

    public IReadOnlyList<JobRecord> All()
    {
        lock (_tx) return _jobs.Values.Select(j => j.Clone()).OrderBy(j => j.JobId, StringComparer.Ordinal).ToList();
    }

    public JobRecord? Get(string jobId)
    {
        lock (_tx) return _jobs.TryGetValue(jobId, out var j) ? j.Clone() : null;
    }

    /// <summary>shk：整条替换 / 放入一个作业（存副本）；作用逻辑：数据库作业库用本类做内存镜像，启动加载与写库失败回滚都经它还原完整状态【迁移方案§2.3.12 E-2】</summary>
    public void Restore(JobRecord job)
    {
        lock (_tx) _jobs[job.JobId] = job.Clone();
    }

    /// <summary>shk：移除一个作业；作用逻辑：数据库作业库新增作业写库失败时撤销内存里的这一条【迁移方案§2.3.12 E-2】</summary>
    public bool Remove(string jobId)
    {
        lock (_tx) return _jobs.Remove(jobId);
    }

    /// <summary>
    /// yzc: 条件认领事务（§3.6 步骤 1）：WHERE Status=New AND Version=@ver；
    ///      同事务落实：每车唯一活动认领、服务点互斥、口容量票据；递增 Version、生成新 ClaimVersion、写 RequestId 与 outbox。
    ///      任一失败 → 整体不生效（影响 0 行）。
    /// </summary>
    public ClaimResult TryClaim(string jobId, long expectedVersion, int rmsId, int nowTick)
    {
        lock (_tx)
        {
            if (!_jobs.TryGetValue(jobId, out var j)) return new ClaimResult(false, "作业不存在");
            if (j.Status != JobStatus.New || j.Version != expectedVersion)
                return new ClaimResult(false, $"CAS 失败：Status={j.Status} Version={j.Version}≠{expectedVersion}");
            // yzc: 仅 NOT EXISTS 不足以挡不同作业抢同车；这里在同一事务锁内检查等价于 (SiteId,RmsId) 活动唯一索引（ST-8）
            if (_jobs.Values.Any(o => o.ClaimedBy == rmsId && IsActive(o.Status)))
                return new ClaimResult(false, $"车{rmsId} 已有活动认领（每车唯一活动意图）");
            if (j.ServicePointKey is not null && _jobs.Values.Any(o => o.JobId != jobId && o.ServicePointKey == j.ServicePointKey && IsActive(o.Status)))
                return new ClaimResult(false, $"服务点 {j.ServicePointKey} 已被占用");
            if (j.PortKey is not null && _portCapacity.TryGetValue(j.PortKey, out var cap)
                && _jobs.Values.Count(o => o.PortKey == j.PortKey && IsActive(o.Status)) >= cap)
                return new ClaimResult(false, $"口 {j.PortKey} 票据已满");

            // yzc: 【章节12-Shk-策略模块】§3.2/ST-25：巷道不做派车期容量限制（无巷道作业令牌、无 LaneBusy），巷内不重叠交执行期方向锁（方案 §8.14）+ 判据①

            // yzc: 全部检查通过，事务提交
            j.Version++;
            j.ClaimVersion++;
            j.Segment = 1;
            j.Status = JobStatus.Claimed;
            j.ClaimedBy = rmsId;
            j.RequestId = RequestIdOf(SiteId, jobId, 1, j.ClaimVersion);
            j.StatusSinceTick = nowTick;
            j.QueuedSinceTick = null;
            j.UnknownSinceTick = null;
            j.LostSinceTick = null;
            _outbox.Add(new OutboxEvent("JobClaimed", jobId, j.ClaimVersion, rmsId, j.RequestId, $"v{j.Version}"));
            return new ClaimResult(true, "ok", j.Version, j.ClaimVersion, j.RequestId);
        }
    }

    /// <summary>yzc: 条件迁移（WHERE ClaimVersion=@cv AND Status=@from），Version 单调递增。</summary>
    public bool Transition(string jobId, long claimVersion, JobStatus from, JobStatus to, int nowTick, Action<JobRecord>? mutate = null)
    {
        lock (_tx)
        {
            if (!_jobs.TryGetValue(jobId, out var j) || j.ClaimVersion != claimVersion || j.Status != from) return false;
            j.Status = to;
            j.Version++;
            j.StatusSinceTick = nowTick;
            mutate?.Invoke(j);
            _outbox.Add(new OutboxEvent($"Job{to}", jobId, claimVersion, j.ClaimedBy, j.RequestId, $"{from}->{to}"));
            return true;
        }
    }

    /// <summary>
    /// yzc: 条件释放回池（§3.6 确定性拒绝/关闭后）：调用方必须已拿到认领级 Closed；
    ///      状态回 New，不刷新 OrderTimeUtc。
    /// </summary>
    public bool ReleaseToPool(string jobId, long claimVersion, int nowTick, string reason)
    {
        lock (_tx)
        {
            if (!_jobs.TryGetValue(jobId, out var j) || j.ClaimVersion != claimVersion || !IsActive(j.Status)) return false;
            // yzc: 段1已取货的作业不因段2拒绝自动回 New（§3.6 有限等待），按业务安全暂停/人工
            if (j.Status == JobStatus.PickedUp || (j.Kind == IntentKind.Transport && j.Segment == 2)) return false;
            var rms = j.ClaimedBy;
            j.Status = j.Kind == IntentKind.Transport ? JobStatus.New : JobStatus.Cancelled;   // yzc: 充电/移位意图不回池，作废后由策略重新建议
            j.Version++;
            j.ClaimedBy = null;
            j.RequestId = null;
            j.StatusSinceTick = nowTick;
            _outbox.Add(new OutboxEvent("JobReleased", jobId, claimVersion, rms, null, reason));
            return true;
        }
    }

    public bool Complete(string jobId, long claimVersion, int nowTick)
    {
        lock (_tx)
        {
            if (!_jobs.TryGetValue(jobId, out var j) || j.ClaimVersion != claimVersion || !IsActive(j.Status)) return false;
            j.Status = JobStatus.Completed;
            j.Version++;
            j.StatusSinceTick = nowTick;
            _outbox.Add(new OutboxEvent("JobCompleted", jobId, claimVersion, j.ClaimedBy, j.RequestId, ""));
            return true;
        }
    }

    public IReadOnlyDictionary<string, int> PortRemaining()
    {
        lock (_tx)
            return _portCapacity.ToDictionary(k => k.Key, k => k.Value - _jobs.Values.Count(o => o.PortKey == k.Key && IsActive(o.Status)), StringComparer.Ordinal);
    }

    // yzc: 【章节12-Shk-策略模块】规格 §6.4：业务事件追加（JobAbortedByDeadlock），与状态迁移同属作业存储 outbox
    public void AppendOutbox(OutboxEvent e)
    {
        lock (_tx) _outbox.Add(e);
    }

    /// <summary>yzc: 【章节12-Shk-策略模块】只读查看 outbox（不清空，诊断/验收用）。</summary>
    public IReadOnlyList<OutboxEvent> PeekOutbox()
    {
        lock (_tx) return _outbox.ToList();
    }

    public IReadOnlyList<OutboxEvent> DrainOutbox()
    {
        lock (_tx)
        {
            var r = _outbox.ToList();
            _outbox.Clear();
            return r;
        }
    }
}

