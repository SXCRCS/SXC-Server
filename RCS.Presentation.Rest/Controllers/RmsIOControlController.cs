using Kean.Application.Query.ViewModels;
using Kean.Domain.Device.Models;
using Kean.Infrastructure.Utilities;
using Microsoft.AspNetCore.Mvc;
using Mysqlx.Crud;
using Newtonsoft.Json.Linq;
using System;
using System.Linq;
using System.Threading.Tasks;
using static Google.Protobuf.WellKnownTypes.Field.Types;

namespace Kean.Presentation.Rest.Controllers
{
    /// <summary>
    /// 指令服务
    /// </summary>
    [ApiController, Route("api/control")]
    public class RmsIOControlController(
        Application.Query.Interfaces.IDeviceService deviceQueryService,     // 设备查询服务
        Application.Command.Interfaces.IInterfaceService interfaceService
    ) : ControllerBase
    {
        /// <summary>
        /// 获取记录列表
        /// </summary>
        /// <param name="open">true 只返回未完结的（不含已取消、已完成）</param>
        /// <response code="200">成功</response>
        [HttpGet]
        [ProducesResponseType(200)]
        public async Task<IActionResult> GetcontrolList(
            [FromQuery] int? controlID,
            [FromQuery] string barcode,
            [FromQuery] int? type,
            [FromQuery] string startCode,
            [FromQuery] string endCode,
            [FromQuery] int? status,
            [FromQuery] string error,
            [FromQuery] DateTime? beginTimeFrom,
            [FromQuery] DateTime? beginTimeTo,
            [FromQuery] DateTime? endTimeFrom,
            [FromQuery] DateTime? endTimeTo,
            [FromQuery] string remark,
            [FromQuery] string sort,
            [FromQuery] int? offset,
            [FromQuery] int? limit,
            [FromQuery] bool open = false)
        {
            var items = await deviceQueryService.GetControlList(controlID, barcode, type, startCode, endCode, status, open, error, beginTimeFrom, beginTimeTo, endTimeFrom, endTimeTo, remark, sort, offset, limit);
            if (offset.HasValue || limit.HasValue)
            {
                var total = await deviceQueryService.GetControlCount(controlID, barcode, type, startCode, endCode, status, open, error, beginTimeFrom, beginTimeTo, endTimeFrom, endTimeTo, remark, sort, offset, limit);
                return StatusCode(200, new { items, total });
            }
            else
            {
                return StatusCode(200, new { items, total = items.Count() });
            }
        }


        /// <summary>
        /// 异常完成 
        /// 只需要更新
        /// Update KUn 3.0  新增 
        /// </summary>
        /// <response code="200">成功</response>
        [HttpPut("{id}")]
        [ProducesResponseType(200)]
        [ProducesResponseType(422)]
        [Log("人工异常完成任务", Data = ["id", "interface1"])]
        public async Task<IActionResult> UpdateErrorComplete(
            [FromRoute] int id,
            [FromMember] string interface1
         )
        {
            var (changed, failure) = await interfaceService.Output("WMS", "ErrorComplete", id.ToString(), null, interface1, false);
            return failure == null && Convert.ToInt32(changed) != 0 ? StatusCode(200) : StatusCode(422, failure);
        }


        /// <summary>
        /// 四向车层间线会在申请一次点位，防止后发先置
        /// Update KUn 4.0 这个任务被人手动完成或者删除了输送任务  就需要补码
        /// </summary>
        /// <param name="device"></param>
        /// <param name="barcode"></param>
        /// <param name="parameters"></param>
        /// <returns></returns>
        [HttpPost, Menu(Menus.Orders)]
        [ProducesResponseType(201)]
        [ProducesResponseType(422)]
        [Log("人工申请选点", Data = ["Device", "Barcode"])]
        public async Task<IActionResult> ManualCreate(
       [FromMember] string device,
       [FromMember] string barcode,
       [FromMember] string parameters)
        {

            var ioControl = await interfaceService.Output("WCS", "GetTaskByBarcode", null, null, barcode, false);
            if (ioControl.Failure != null || ioControl.Response is not JObject valueJ)
            {
                return StatusCode(422, ioControl.Failure);
            }
            var amMaiID = valueJ.Value<string>("WmsId");
            var destination = valueJ.Value<string>("Destination");
            JObject jObj = new JObject
            {
                ["Type"] = 5,
                ["Warehouse"] = 1,
                ["Device"] = device,
                ["barcode"] = barcode,   // 键名和扫码器申请的一样，写申请表时按它取
                ["weight"] = amMaiID,
                ["size"] = destination
            };
            //string json = $"{{\"Type\":{5},\"Warehouse\":\"{1}\",\"Device\":\"{next.Original}\",\"Barcode\":\"{next.Barcode}\",\"Parameter\":\"{amMaiID}\",\"size\":\"{currentCell.cell_code}\"}}";
            var trigger = new Trigger
            {
                Id = 5,
                Warehouse = 1,
                Device = destination,
                Parameter = jObj,
                Timestamp = DateTime.Now
            };
            var (_, failure) = await interfaceService.Output(
                scope: "WMS",
                function: "Apply",
                unique: null,
                message: JsonHelper.Serialize(trigger),
                data: trigger,
                false);

            return failure == null ? StatusCode(201) : StatusCode(422, failure);
        }






    }
}
