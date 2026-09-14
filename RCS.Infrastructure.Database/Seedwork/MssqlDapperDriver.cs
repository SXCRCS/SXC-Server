namespace Kean.Infrastructure.Database
{
    /// <summary>
    /// 基于 Dapper 的 SQL Server 数据库驱动
    /// </summary>
    /// <param name="connectionString">数据库连接字符串</param>
    internal sealed class MssqlDapperDriver(string connectionString) : IDriver
    {
        /// <summary>
        /// 创建数据库连接
        /// </summary>
        /// <returns>数据库连接</returns>
        public IDbContext CreateContext()
        {
            IDbContext context = new MssqlDapperContext(connectionString);
            context.Connection.Open();
            return context;
        }
    }
}
