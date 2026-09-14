using Kean.Application.Utilities.Interfaces;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Kean.Presentation.Rest.Controllers
{
    /// <summary>
    /// 通用服务 KUn 3.0 基础写法  宋泓锟快速查询
    /// </summary>
    [ApiController, Route("api")]
    [ApiExplorerSettings(IgnoreApi = true)]
    public class UtilitiesController(
        ICrudService crudService    // 通用增删改查服务
    ) : ControllerBase
    {
        /// <summary>
        /// 获取资源列表
        /// </summary>
        /// <response code="200">成功</response>
        [HttpGet("{resource}")]
        [ProducesResponseType(200)]
        public async Task<IActionResult> Get(
            [FromRoute] string resource,
            [FromQuery] IDictionary<string, string> parameters)
        {
            string sort = null;
            int? offset = null;
            int? limit = null;
            var parameter = parameters.FirstOrDefault(p => p.Key.Equals("sort", StringComparison.OrdinalIgnoreCase));
            if (parameter.Key != null)
            {
                sort = parameter.Value;
                parameters.Remove(parameter);
            }
            parameter = parameters.FirstOrDefault(p => p.Key.Equals("offset", StringComparison.OrdinalIgnoreCase));
            if (parameter.Key != null)
            {
                if (int.TryParse(parameter.Value, out var i))
                {
                    offset = i;
                }
                parameters.Remove(parameter);
            }
            parameter = parameters.FirstOrDefault(p => p.Key.Equals("limit", StringComparison.OrdinalIgnoreCase));
            if (parameter.Key != null)
            {
                if (int.TryParse(parameter.Value, out var i))
                {
                    limit = i;
                }
                parameters.Remove(parameter);
            }
            var items = await crudService.GetList(resource, parameters, sort, offset, limit);
            if (offset.HasValue || limit.HasValue)
            {
                var total = await crudService.GetCount(resource, parameters);
                return StatusCode(200, new { items, total });
            }
            else
            {
                return StatusCode(200, new { items, total = items.Count() });
            }
        }

        /// <summary>
        /// 获取资源项
        /// </summary>
        /// <response code="200">成功</response>
        [HttpGet("{resource}/{id}")]
        [ProducesResponseType(200)]
        public async Task<IActionResult> Get(
            [FromRoute] string resource,
            [FromRoute] string id)
        {
            return StatusCode(200, await crudService.GetItem(resource, id));
        }

        /// <summary>
        /// 创建资源
        /// </summary>
        /// <response code="201">成功</response>
        [HttpPost("{resource}")]
        [ProducesResponseType(201)]
        [Log("创建通用资源", Data = ["resource", "data"])]
        public async Task<IActionResult> Create(
            [FromRoute] string resource,
            [FromBody] JObject data)
        {
            return StatusCode(201, await crudService.Create(resource, data));
        }

        /// <summary>
        /// 修改资源
        /// </summary>
        /// <response code="200">成功</response>
        [HttpPut("{resource}/{id}")]
        [ProducesResponseType(200)]
        [Log("修改通用资源", Data = ["resource", "data"])]
        public async Task<IActionResult> Modify(
            [FromRoute] string resource,
            [FromRoute] string id,
            [FromBody] JObject data)
        {
            await crudService.Modify(resource, id, data);
            return StatusCode(200);
        }

        /// <summary>
        /// 删除资源
        /// </summary>
        /// <response code="204">成功</response>
        [HttpDelete("{resource}/{id}")]
        [ProducesResponseType(204)]
        [Log("删除通用资源", Data = ["resource"])]
        public async Task<IActionResult> Delete(
            [FromRoute] string resource,
            [FromRoute] string id)
        {
            await crudService.Delete(resource, [id]);
            return StatusCode(204);
        }

        /// <summary>
        /// 批量处理资源
        /// </summary>
        /// <response code="200">成功</response>
        /// <response code="405">方法不支持</response>
        [HttpPost("{resource}/batch")]
        [ProducesResponseType(200)]
        [ProducesResponseType(405)]
        [Log("批量操作通用资源", Data = ["resource", "batch"])]
        public async Task<IActionResult> Batch(
            [FromRoute] string resource,
            [FromBody] Batch<string> batch)
        {
            switch (batch.Method)
            {
                case BatchMethod.Delete:
                    await crudService.Delete(resource, batch.Data);
                    return StatusCode(200);
                default:
                    return StatusCode(405);
            }
        }
    }
}
