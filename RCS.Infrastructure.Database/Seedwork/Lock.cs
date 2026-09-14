namespace Kean.Infrastructure.Database
{
    /// <summary>
    /// 锁
    /// </summary>
    public enum Lock
    {
        /// <summary>
        /// 共享锁
        /// </summary>
        Slock,

        /// <summary>
        /// 排他锁
        /// </summary>
        Xlock,
        /// <summary>
        /// Update KUn 6.0 不加锁
        /// </summary>
        NoLock
    }
}
