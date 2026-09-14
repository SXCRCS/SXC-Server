namespace Kean.Infrastructure.Hangfire
{
    /// <summary>
    /// Hangfire 配置项
    /// </summary>
    public sealed class HangfireOptions
    {
        /// <summary>
        /// 定时作业集合
        /// </summary>
        public RecurringJobCollection RecurringJobs { get; set; } = new();
    }
}
