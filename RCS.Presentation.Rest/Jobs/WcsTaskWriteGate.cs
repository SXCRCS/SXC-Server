using System;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Presentation.Rest.Jobs
{
    /// <summary>
    /// Update KUn 109.0: 写任务互斥门闩（发送优先 / 完成可跳过），降低跨 Job 同秒死锁
    /// </summary>
    public static class WcsTaskWriteGate
    {
        private static readonly SemaphoreSlim Gate = new(1, 1);

        /// <summary>
        /// 尝试进入写任务临界区；超时返回 false（由调用方决定跳过本轮）
        /// </summary>
        public static async Task<bool> TryEnterAsync(TimeSpan timeout)
        {
            return await Gate.WaitAsync(timeout).ConfigureAwait(false);
        }

        public static void Exit()
        {
            try
            {
                Gate.Release();
            }
            catch (SemaphoreFullException)
            {
                // 未持有锁时 Release 忽略，避免二次异常
            }
        }
    }
}
