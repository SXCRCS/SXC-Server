using Hangfire;
using Hangfire.Common;
using Hangfire.Server;
using System;
using System.Collections.Concurrent;

namespace Kean.Infrastructure.Hangfire
{
    /// <summary>
    /// 禁止重复执行任务：上一次没结束，本次直接取消。
    /// 标记只在本进程内有效，作业结束才释放，不按时间过期。
    /// 同一台服务器部署多个服务端时，各服务端的 Hangfire:RedisStorage:Database 必须不同，否则会互相执行对方的作业。
    /// </summary>
    [AttributeUsage(AttributeTargets.Method)]//定义AttributeUsage 是特性类   AttributeTargets.Method 是指要贴在对应方法 还是类上
    public sealed class DisallowConcurrentExecutionAttribute : JobFilterAttribute, IServerFilter
    {
        private static readonly ConcurrentDictionary<string, byte> _running = new(); // 正在运行的作业

        /*
         * 实现 Hangfire.Server.IServerFilter.OnPerforming(PerformingContext filterContext) 方法
         */
        public void OnPerforming(PerformingContext filterContext) =>
            filterContext.Canceled = !_running.TryAdd(Key(filterContext.BackgroundJob), 0);

        /*
         * 实现 Hangfire.Server.IServerFilter.OnPerformed(PerformedContext filterContext) 方法
         * 作业异常时也会执行；本过滤器自己取消的作业不会执行，不会误删正在运行的标记
         */
        public void OnPerformed(PerformedContext filterContext) =>
            _running.TryRemove(Key(filterContext.BackgroundJob), out _);

        private static string Key(BackgroundJob job) =>
            $"{job.Job.Type.FullName}-{job.Job.Method.Name}-{string.Join('-', job.Job.Args)}";
    }
}
