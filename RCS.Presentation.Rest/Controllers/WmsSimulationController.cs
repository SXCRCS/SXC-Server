#nullable enable
using Kean.Application.Query.Interfaces;
using Kean.Application.Query.ViewModels;
using Microsoft.AspNetCore.Mvc;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Presentation.Rest.Controllers
{
    /// <summary>
    /// 模拟出入库的选站台、选货位，只读。下单仍走 WMS 的接单接口
    /// </summary>
    [ApiController, Route("api/wms-simulation")]
    public class WmsSimulationController(
        IWmsSimulationQuery simulationQuery
    ) : ControllerBase
    {
        [HttpGet("layers/{layer:int}"), Menu(Menus.Monitor, Menus.Orders)]
        public async Task<IActionResult> GetLayer(int layer, CancellationToken stop) =>
            await simulationQuery.GetLayerAsync(layer, stop) is { } view
                ? Ok(view)
                : StatusCode(503, new { message = "内核未运行" });

        [HttpGet("plan"), Menu(Menus.Monitor, Menus.Orders)]
        public async Task<IActionResult> Plan([FromQuery] WmsPlanRequest request, CancellationToken stop) =>
            await simulationQuery.PlanAsync(request, stop) is { } plan
                ? Ok(plan)
                : StatusCode(503, new { message = "内核未运行" });
    }
}
