using AutoMapper;
using Kean.Infrastructure.Database;
using System;

namespace Kean.Application.Query
{
    /// <summary>
    /// 扩展方法
    /// </summary>
    internal static class ExtensionMethods
    {
        /// <summary>
        /// 排序
        /// </summary>
        /// <typeparam name="TEntity">实体类型</typeparam>
        /// <typeparam name="TViewModel">视图类型</typeparam>
        /// <param name="schema">数据库对象</param>
        /// <param name="sort">排序信息：视图字段名，前面加 ~ 为倒序；多个字段用逗号隔开，按先后生效</param>
        /// <param name="mapper">映射器</param>
        /// <returns>数据库对象</returns>
        internal static ISchema<TEntity> Sort<TEntity, TViewModel>(this ISchema<TEntity> schema, string sort, IMapper mapper) where TEntity : IEntity
        {
            foreach (var item in (sort ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var order = item[0] == '~' ? Order.Descending : Order.Ascending;
                var column = order == Order.Descending ? item[1..] : item;
                var expression = mapper.GetPropertyMapExpression<TEntity, TViewModel>(column);
                if (expression != null)
                {
                    schema = schema.OrderBy(expression, order);
                }
            }
            return schema;
        }

        /// <summary>
        /// 分页
        /// </summary>
        /// <typeparam name="TEntity">实体类型</typeparam>
        /// <param name="schema">数据库对象</param>
        /// <param name="offset">偏移</param>
        /// <param name="limit">限制</param>
        /// <returns>数据库对象</returns>
        internal static ISchema<TEntity> Page<TEntity>(this ISchema<TEntity> schema, int? offset, int? limit) where TEntity : IEntity
        {
            if (offset.HasValue)
            {
                schema = schema.Skip(offset.Value);
            }
            if (limit.HasValue)
            {
                schema = schema.Take(limit.Value);
            }
            return schema;
        }
    }
}
