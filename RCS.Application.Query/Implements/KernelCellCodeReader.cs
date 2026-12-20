using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Kean.Application.Query.Implements
{
    /// <summary>
    /// 内核 (layer, cell_idx) → 地图格码。只按需加载本次用到的格，不把整张地图读进内存。
    /// </summary>
    internal sealed class KernelCellCodeReader(IDefaultDb database)
    {
        /// <summary>站点当前运行的地图版本；站点未运行过时返回 null。</summary>
        internal async Task<long?> CurrentBuildAsync(string site) =>
            (await database.From<site_runtime>().Lock(Infrastructure.Database.Lock.NoLock).Where(x => x.site_id == site).Select()).FirstOrDefault()?.build_id;

        internal async Task<CellCodeMap> LoadAsync(string site, long build, IEnumerable<(int Layer, int CellIdx)> keys)
        {
            var wanted = keys.ToHashSet();
            if (wanted.Count == 0) return CellCodeMap.Empty;
            var indexes = wanted.Select(k => k.CellIdx).Distinct().ToList();
            var rows = await database.From<cell>().Lock(Infrastructure.Database.Lock.NoLock)
                .Where(x => x.site_id == site && x.build_id == build && indexes.Contains(x.cell_idx))
                .Select();
            return new(rows.Where(r => wanted.Contains((r.layer, r.cell_idx)))
                .ToDictionary(r => (r.layer, r.cell_idx), r => r.cell_code));
        }
    }

    /// <summary>某一地图版本下已加载的格码。</summary>
    internal sealed class CellCodeMap(IReadOnlyDictionary<(int Layer, int CellIdx), string> codes)
    {
        internal static readonly CellCodeMap Empty = new(new Dictionary<(int, int), string>());

        internal string Code(int layer, int cellIdx) => codes.TryGetValue((layer, cellIdx), out var code) ? code : null;
    }
}
