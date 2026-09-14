using AutoMapper;
using Kean.Application.Query.Interfaces;
using Kean.Application.Query.ViewModels;
using Kean.Infrastructure.Database;
using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Kean.Application.Query.Implements
{
    /// <summary>
    /// 接口查询服务实现
    /// </summary>
    public sealed class InterfaceService(
        IMapper mapper,     // 模型映射
        IDefaultDb database // 默认数据库
    ) : IInterfaceService
    {
        /*
         * 实现 Kean.Application.Query.Interfaces.IInterfaceService.GetInterfaceCount 方法
         */
        public async Task<int> GetInterfaceCount(string type, string scope, string function, string unique, bool? result, DateTime? timeFrom, DateTime? timeTo)
        {
            return (int)(await GetInterfaceSchema(type, scope, function, unique, result, timeFrom, timeTo)
                .Single(i => new { Count = Function.Count(i.INF_ID) }))
                .Count;
        }

        /*
         * 实现 Kean.Application.Query.Interfaces.IInterfaceService.GetInterfaceList 方法
         */
        public async Task<IEnumerable<Interface>> GetInterfaceList(string type, string scope, string function, string unique, bool? result, DateTime? timeFrom, DateTime? timeTo, string sort, int? offset, int? limit)
        {
            var schema = GetInterfaceSchema(type, scope, function, unique, result, timeFrom, timeTo)
                .Page(offset, limit);
            schema = sort == null ?
                schema.OrderBy(i => i.INF_ID, Infrastructure.Database.Order.Descending) :
                schema.Sort<T_INF_HIS, Interface>(sort, mapper);
            return mapper.Map<IEnumerable<Interface>>(await schema.Select());
        }

        /*
         * 组织 GetInterface 相关方法的条件
         */
        private ISchema<T_INF_HIS> GetInterfaceSchema(string type, string scope, string function, string unique, bool? result, DateTime? timeFrom, DateTime? timeTo)
        {
            var schema = database.From<T_INF_HIS>();
            if (type != null)
            {
                schema = schema.Where(i => i.INF_TYPE == type);
            }
            if (scope != null)
            {
                schema = schema.Where(i => i.INF_SCOPE == scope);
            }
            if (function != null)
            {
                schema = schema.Where(i => i.INF_FUNC.StartsWith(function));
            }
            if (unique != null)
            {
                schema = schema.Where(i => i.INF_UNIQUE == unique);
            }
            if (result != null)
            {
                schema = schema.Where(i => i.EXEC_RESULT == result.Value);
            }
            if (timeFrom.HasValue)
            {
                schema = schema.Where(i => i.INF_TIME >= timeFrom.Value);
            }
            if (timeTo.HasValue)
            {
                schema = schema.Where(i => i.INF_TIME <= timeTo.Value.AddDays(1));
            }
            return schema;
        }
    }
}
