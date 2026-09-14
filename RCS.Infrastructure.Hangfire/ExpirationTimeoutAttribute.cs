using Hangfire.Common;
using Hangfire.States;
using Hangfire.Storage;
using System;

namespace Kean.Infrastructure.Hangfire
{
    /// <summary>
    /// 过期时间
    /// </summary>
    public sealed class ExpirationTimeoutAttribute : JobFilterAttribute, IApplyStateFilter
    {
        /// <summary>
        /// 获取或设置过期时间
        /// </summary>
        public TimeSpan TimeSpan { get; set; } = TimeSpan.Zero;

        /*
         * 实现 Hangfire.Storage.IApplyStateFilter.OnStateApplied(ApplyStateContext filterContext, IWriteOnlyTransaction transaction) 方法
         */
        public void OnStateApplied(ApplyStateContext filterContext, IWriteOnlyTransaction transaction)
        {
            filterContext.JobExpirationTimeout = TimeSpan;
        }

        /*
         * 实现 Hangfire.Storage.IApplyStateFilter.OnStateUnapplied(ApplyStateContext context, IWriteOnlyTransaction transaction) 方法
         */
        public void OnStateUnapplied(ApplyStateContext context, IWriteOnlyTransaction transaction)
        {
            context.JobExpirationTimeout = TimeSpan;
        }
    }
}
