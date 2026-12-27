using Kean.Infrastructure.Database.Repository.Default;

namespace Kean.Infrastructure.Database.Repository.Wms
{
    /// <summary>
    /// WMS 库里的表：表名前带上库名，在本地库的连接上读写，跟着本地库一起提交、一起回滚
    /// </summary>
    public sealed class WmsDb(IDefaultDb database) : IWmsDb
    {
        /*
         * 实现 Kean.Infrastructure.Database.Repository.Wms.IWmsDb.From<T>()
         * 库名后面两个点 = 该账号在那个库里的默认架构，和单独连过去一样
         */
        public ISchema<T> From<T>()
             where T : IEntity
            => database.From<T>($"[{Configuration.WmsDatabase.Replace("]", "]]")}]..[{typeof(T).Name}]");
    }
}
