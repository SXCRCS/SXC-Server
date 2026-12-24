#nullable enable
using Kean.Application.Query.ViewModels;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Application.Query.Interfaces;

/// <summary>模拟出入库：替 WMS 选站台和货位，只读，不下单。内核未启动或非 Active 时各方法返回空</summary>
public interface IWmsSimulationQuery
{
    /// <param name="layer">没有这一层时取第一层</param>
    Task<WmsSimulationLayerView?> GetLayerAsync(int layer, CancellationToken stop);
    Task<WmsPlanView?> PlanAsync(WmsPlanRequest request, CancellationToken stop);
}
