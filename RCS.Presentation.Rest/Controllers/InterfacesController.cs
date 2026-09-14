using Microsoft.AspNetCore.Mvc;
using OfficeOpenXml;
using System;
using System.Linq;
using System.Threading.Tasks;

namespace Kean.Presentation.Rest.Controllers
{
    /// <summary>
    /// 接口服务
    /// </summary>
    [ApiController, Route("api/interfaces")]
    public class InterfacesController(
        Application.Query.Interfaces.IInterfaceService interfaceQueryService    // 任务查询服务
    ) : ControllerBase
    {
        /// <summary>
        /// 获取接口列表
        /// </summary>
        /// <response code="200">成功</response>
        [HttpGet]
        [ProducesResponseType(200)]
        public async Task<IActionResult> GetList(
            [FromQuery] string type,
            [FromQuery] string scope,
            [FromQuery] string function,
            [FromQuery] string unique,
            [FromQuery] bool? result,
            [FromQuery] DateTime? timestampFrom,
            [FromQuery] DateTime? timestampTo,
            [FromQuery] string sort,
            [FromQuery] int? offset,
            [FromQuery] int? limit)
        {
            var items = await interfaceQueryService.GetInterfaceList(type, scope, function, unique, result, timestampFrom, timestampTo, sort, offset, limit);
            if (offset.HasValue || limit.HasValue)
            {
                var total = await interfaceQueryService.GetInterfaceCount(type, scope, function, unique, result, timestampFrom, timestampTo);
                return StatusCode(200, new { items, total });
            }
            else
            {
                return StatusCode(200, new { items, total = items.Count() });
            }
        }

        /// <summary>
        /// 导出接口列表
        /// </summary>
        /// <response code="200">成功</response>
        [HttpGet("excel")]
        [ProducesResponseType(200)]
        public async Task<IActionResult> Export(
            [FromQuery] string type,
            [FromQuery] string scope,
            [FromQuery] string function,
            [FromQuery] string unique,
            [FromQuery] bool? result,
            [FromQuery] DateTime? timestampFrom,
            [FromQuery] DateTime? timestampTo)
        {
            using var package = new ExcelPackage();
            var worksheet = package.Workbook.Worksheets.Add("Sheet1");
            var column = 0;
            worksheet.Cells[1, ++column].Value = "系统";
            worksheet.Cells[1, ++column].Value = "类型";
            worksheet.Cells[1, ++column].Value = "调用时间";
            worksheet.Cells[1, ++column].Value = "处理时间";
            worksheet.Cells[1, ++column].Value = "事件";
            worksheet.Cells[1, ++column].Value = "结果";
            worksheet.Cells[1, ++column].Value = "重试次数";
            worksheet.Cells[1, ++column].Value = "备注";
            worksheet.Cells[1, ++column].Value = "报文";
            var index = 1;
            foreach (var item in await interfaceQueryService.GetInterfaceList(type, scope, function, unique, result, timestampFrom, timestampTo, null, null, null))
            {
                index++;
                column = 0;
                worksheet.Cells[index, ++column].Value = item.Scope;
                worksheet.Cells[index, ++column].Value = item.Type;
                worksheet.Cells[index, ++column].Value = item.Timestamp;
                worksheet.Cells[index, column].Style.Numberformat.Format = "yyyy-MM-dd HH:mm:ss";
                worksheet.Cells[index, ++column].Value = item.Logged;
                worksheet.Cells[index, column].Style.Numberformat.Format = "yyyy-MM-dd HH:mm:ss";
                worksheet.Cells[index, ++column].Value = item.Function;
                worksheet.Cells[index, ++column].Value = item.Result ? "√" : "×";
                worksheet.Cells[index, ++column].Value = item.Index;
                worksheet.Cells[index, ++column].Value = item.Remark;
                worksheet.Cells[index, ++column].Value = item.Message;
            }
            return File(package.GetAsByteArray(), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet");
        }
    }
}
