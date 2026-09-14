namespace Kean.Infrastructure.Database.Repository.Default
{
    /// <summary>
    /// 默认数据库连接
    /// </summary>
    public sealed class DefaultDb(IDatabaseCollection databaseCollection) : 
        AbstractDatabase(databaseCollection, "Default"), IDefaultDb
    {
    }
}
