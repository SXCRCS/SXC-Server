namespace Kean.Infrastructure.Database.Repository.Wms
{
    /// <summary>
    /// 表示 WMS 库里的表。没有自己的连接：和本地库共用一条连接、一个事务，一次提交
    /// </summary>
    public interface IWmsDb
    {
        /// <summary>
        /// 指定对象目标
        /// </summary>
        /// <typeparam name="T">数据库对象映射的实体类型</typeparam>
        ISchema<T> From<T>()
             where T : IEntity;
    }
}
