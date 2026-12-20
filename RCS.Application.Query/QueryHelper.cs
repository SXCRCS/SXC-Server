using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;

namespace Kean.Application.Query
{
    /// <summary>
    /// 查询结果在内存里拼接时共用的小工具
    /// </summary>
    internal static class QueryHelper
    {
        private static readonly string[] TextTimes =
        [
            "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd HH:mm:ss.FFFFFFF", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF",
            "yyyy-MM-dd HH:mm", "yyyy-MM-dd", "yyyy/MM/dd"
        ];

        /// <summary>
        /// 按一批键查询：去重、去空，每次最多 1000 个，避免 IN 参数过多
        /// </summary>
        internal static async Task<List<TRow>> SelectIn<TKey, TRow>(IEnumerable<TKey> keys, Func<TKey[], Task<IEnumerable<TRow>>> select)
        {
            var rows = new List<TRow>();
            foreach (var part in keys.Where(k => k != null).Distinct().Chunk(1000))
            {
                rows.AddRange(await select(part).ConfigureAwait(false));
            }
            return rows;
        }

        /// <summary>
        /// 历史表的文本时间，认不出来返回 null
        /// </summary>
        internal static DateTime? ParseTime(string text) =>
            DateTime.TryParseExact(text?.Trim(), TextTimes, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) ? time : null;

        /// <summary>
        /// 接口统一的时间文本 yyyy-MM-ddTHH:mm:ss
        /// </summary>
        internal static string TimeText(DateTime? time) => time?.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);

        /// <summary>
        /// 间隔秒数（按整秒算）
        /// </summary>
        internal static int? Seconds(DateTime? from, DateTime? to) =>
            from.HasValue && to.HasValue ? (int)(to.Value.Ticks / TimeSpan.TicksPerSecond - from.Value.Ticks / TimeSpan.TicksPerSecond) : null;
    }
}
