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
        NoLock,

        /// <summary>
        /// 行级更新锁（UPDLOCK, ROWLOCK）
        /// </summary>
        Ulock,

        /// <summary>
        /// 范围更新锁（UPDLOCK, HOLDLOCK）
        /// </summary>
        UHoldLock
    }
}
