using Kean.Infrastructure.Database.Repository.Wms.Entities;
using System;
using System.Linq.Expressions;

namespace Kean.Application.Query.Implements
{
    /// <summary>
    /// 未完结控制单的口径：不是已取消，也不是已完成。
    /// 标了完成却没有结束时间的仍算未完结：历史页按结束日期查不到它，要留在业务任务页核对
    /// </summary>
    internal static class OpenOrder
    {
        internal static readonly Expression<Func<V_IO_CONTROL, bool?>> Filter = c =>
            c.CONTROL_STATUS == null || (c.CONTROL_STATUS != 900 && (c.CONTROL_STATUS != 999 || c.CONTROL_END_TIME == null));
    }
}
