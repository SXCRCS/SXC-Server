using Kean.Application.Command.ViewModels;
using Kean.Domain;
using Microsoft.AspNetCore.Mvc;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Kean.Presentation.Rest.Controllers
{
    /// <summary>
    /// 角色服务
    /// </summary>
    [ApiController, Route("api/roles")]
    public class RolesController(
        Application.Command.Interfaces.IBasicService basicCommandService,   // 基础信息命令服务
        Application.Query.Interfaces.IBasicService basicQueryService        // 基础信息查询服务
    ) : ControllerBase
    {
        /// <summary>
        /// 获取角色列表
        /// </summary>
        /// <response code="200">成功</response>
        [HttpGet]
        [ProducesResponseType(200)]
        public async Task<IActionResult> GetList(
            [FromQuery] string name,
            [FromQuery] string sort,
            [FromQuery] int? offset,
            [FromQuery] int? limit)
        {
            var items = await basicQueryService.GetRoleList(name, sort, offset, limit);
            if (offset.HasValue || limit.HasValue)
            {
                var total = await basicQueryService.GetRoleCount(name);
                return StatusCode(200, new { items, total });
            }
            else
            {
                return StatusCode(200, new { items, total = items.Count() });
            }
        }

        /// <summary>
        /// 创建角色
        /// </summary>
        /// <response code="201">成功</response>
        /// <response code="409">角色已存在</response>
        /// <response code="422">请求内容错误</response>
        [HttpPost, Menu(Menus.Role)]
        [ProducesResponseType(201)]
        [ProducesResponseType(409)]
        [ProducesResponseType(422)]
        [Log("创建角色信息", Data = ["role"])]
        public async Task<IActionResult> Create(
            [FromBody] Role role)
        {
            var result = await basicCommandService.CreateRole(role);
            return result switch
            {
                { Id: > 0 } => StatusCode(201, result.Id),
                { Failure.ErrorCode: nameof(ErrorCode.Conflict) } => StatusCode(409, result.Failure),
                _ => StatusCode(422, result.Failure)
            };
        }

        /// <summary>
        /// 修改角色
        /// </summary>
        /// <response code="200">成功</response>
        /// <response code="409">角色已存在</response>
        /// <response code="410">角色已删除</response>
        /// <response code="422">请求内容错误</response>
        [HttpPut("{id}"), Menu(Menus.Role)]
        [ProducesResponseType(200)]
        [ProducesResponseType(409)]
        [ProducesResponseType(410)]
        [ProducesResponseType(422)]
        [Log("修改角色信息", Data = ["role"])]
        public async Task<IActionResult> Modify(
            [FromRoute] int id,
            [FromBody] Role role)
        {
            role.Id = id;
            var result = await basicCommandService.ModifyRole(role);
            return result switch
            {
                { Success: true } => StatusCode(200),
                { Failure.ErrorCode: nameof(ErrorCode.Conflict) } => StatusCode(409, result.Failure),
                { Failure.ErrorCode: nameof(ErrorCode.Gone) } => StatusCode(410, result.Failure),
                _ => StatusCode(422, result.Failure)
            };
        }

        /// <summary>
        /// 批量处理角色
        /// </summary>
        /// <response code="200">成功</response>
        /// <response code="405">方法不支持</response>
        [HttpPost("batch"), Menu(Menus.Role)]
        [ProducesResponseType(200)]
        [ProducesResponseType(405)]
        [Log("批量操作角色信息", Data = ["batch"])]
        public async Task<IActionResult> Batch(
            [FromBody] Batch<int> batch)
        {
            return batch.Method switch
            {
                BatchMethod.Delete => StatusCode(200, await basicCommandService.DeleteRole(batch.Data)),
                _ => StatusCode(405)
            };
        }

        /// <summary>
        /// 获取角色菜单
        /// </summary>
        /// <response code="200">成功</response>
        [HttpGet("{id}/menu")]
        [ProducesResponseType(200)]
        public async Task<IActionResult> MenuPermission(
            [FromRoute] int id)
        {
            var (Menu, Permission) = await basicQueryService.GetRoleMenuPermission(id);
            return StatusCode(200, new
            {
                Menu,
                Permission
            });
        }

        /// <summary>
        /// 设置角色菜单
        /// </summary>
        /// <response code="200">成功</response>
        /// <response code="410">角色已删除</response>
        /// <response code="422">请求内容错误</response>
        [HttpPost("{id}/menu"), Menu(Menus.Role)]
        [ProducesResponseType(200)]
        [ProducesResponseType(410)]
        [ProducesResponseType(422)]
        [Log("配置角色菜单权限", Data = ["permission"])]
        public async Task<IActionResult> MenuPermission(
            [FromRoute] int id,
            [FromBody] IEnumerable<int> permission)
        {
            var result = await basicCommandService.SetRoleMenuPermission(id, permission);
            return result switch
            {
                { Success: true } => StatusCode(200),
                { Failure.ErrorCode: nameof(ErrorCode.Gone) } => StatusCode(410, result.Failure),
                _ => StatusCode(422, result.Failure)
            };
        }
    }
}
