namespace Kean.Infrastructure.NoSql.Redis
{
    /// <summary>
    /// 基于 StackExchange.Redis 的驱动
    /// </summary>
    /// <param name="connectionString">缓存连接字符串</param>
    /// <param name="database">DB 索引</param>
    internal sealed class StackExchangeDriver(string connectionString, int database) : IDriver
    {
        /*
         * 实现 Kean.Infrastructure.NoSql.Redis.IDriver.CreateContext ，表示创建缓存连接
         */
        public IContext CreateContext()
        {
            return new StackExchangeContext(connectionString, database);
        }
    }
}
