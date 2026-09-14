namespace Kean.Infrastructure.Database.Repository.Wms
{
    /// <summary>
    /// WMS 数据库连接
    /// </summary>
    public sealed class WmsDb(IDatabaseCollection databaseCollection) : 
        AbstractDatabase(databaseCollection, "Wms"), IWmsDb
    {
    }
}
