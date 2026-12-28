using Kean.Application.Command.ViewModels;
using Kean.Domain;
using Microsoft.AspNetCore.Mvc;
using System;
using System.Linq;
using System.Threading.Tasks;
using System.Web;

namespace Kean.Presentation.Rest.Controllers
{
    /// <summary>
    /// 用户服务
    /// </summary>
    [ApiController, Route("api/users")]
    public class UsersController(
        Application.Command.Interfaces.IBasicService basicCommandService,       // 基础信息命令服务
        Application.Query.Interfaces.IBasicService basicQueryService,           // 基础信息查询服务
        Application.Command.Interfaces.IIdentityService identityCommandService, // 身份命令服务
        Application.Query.Interfaces.IIdentityService identityQueryService,     // 身份查询服务
        Application.Command.Interfaces.IMessageService messageCommandService,   // 消息命令服务
        Application.Query.Interfaces.IMessageService messageQueryService        // 消息查询服务
    ) : ControllerBase
    {
        #region 当前用户操作

        /// <summary>
        /// 获取当前用户
        /// </summary>
        /// <response code="200">成功</response>
        [HttpGet("current")]
        [ProducesResponseType(200)]
        public async Task<IActionResult> GetProfile(
            [FromMiddleware] int session)
        {
            var user = await identityQueryService.GetUser(session);
            return StatusCode(200, user);
        }

        /// <summary>
        /// 修改当前用户的头像
        /// </summary>
        /// <response code="200">成功</response>
        /// <response code="422">图像内容错误</response>
        [HttpPut("current/profile")]
        [ProducesResponseType(200)]
        [ProducesResponseType(422)]
        [Log("修改头像", Data = ["user"])]
        public async Task<IActionResult> ModifyAvatar(
            [FromBody] User user,
            [FromMiddleware] int session)
        {
            user.Id = session;
            var result = await identityCommandService.ModifyAvatar(user);
            return result.Success ?
                StatusCode(200) :
                StatusCode(422, result.Failure);
        }

        /// <summary>
        /// 初始化当前用户的密码
        /// </summary>
        /// <response code="201">成功</response>
        /// <response code="405">密码已经初始化，不允许操作</response>
        /// <response code="422">密码格式错误</response>
        [HttpPost("current/password")]
        [ProducesResponseType(201)]
        [ProducesResponseType(405)]
        [ProducesResponseType(422)]
        [Log("创建密码")]
        public async Task<IActionResult> InitializePassword(
            [FromBody] Password password,
            [FromMiddleware] int session)
        {
            password.Id = session;
            var result = await identityCommandService.InitializePassword(password);
            return result switch
            {
                { Failure.ErrorCode: nameof(ErrorCode.MethodNotAllowed) } => StatusCode(405, result.Failure),
                { Failure.ErrorCode: nameof(ErrorCode.Unprocessable) } => StatusCode(422, result.Failure),
                _ => StatusCode(201)
            };
        }

        /// <summary>
        /// 修改当前用户的密码
        /// </summary>
        /// <response code="200">成功</response>
        /// <response code="422">原密码错误或新密码格式错误</response>
        [HttpPut("current/password")]
        [ProducesResponseType(200)]
        [ProducesResponseType(422)]
        [Log("修改密码")]
        public async Task<IActionResult> ModifyPassword(
            [FromBody] Password password,
            [FromMiddleware] int session)
        {
            password.Id = session;
            var result = await identityCommandService.ModifyPassword(password);
            return result.Success ?
                StatusCode(200) :
                StatusCode(422, result.Failure);
        }

        /// <summary>
        /// 获取当前用户菜单
        /// </summary>
        /// <response code="200">成功</response>
        [HttpGet("current/routes")]
        [ProducesResponseType(200)]
        public async Task<IActionResult> GetMenu(
            [FromMiddleware] int session)
        {
            var menu = await identityQueryService.GetMenu(session);
            return StatusCode(200, menu);
        }

        /// <summary>
        /// 当前用户对指定路由的访问权限
        /// </summary>
        /// <response code="200">成功</response>
        /// <response code="403">没有权限</response>
        /// <response code="419">密码失效</response>
        /// <response code="428">密码未初始化</response>
        [HttpGet("current/routes/{url}")]
        [ProducesResponseType(200)]
        [ProducesResponseType(403)]
        [ProducesResponseType(419)]
        [ProducesResponseType(428)]
        public async Task<IActionResult> CheckPermission(
            [FromRoute] string url,
            [FromMiddleware] string token)
        {
            var igrone = new string[]
            {
                HttpUtility.UrlEncode("/")
            };
            var result = await identityCommandService.Navigate(token, url, igrone);
            return result switch
            {
                { Permission: not null } => StatusCode(200, result.Permission),
                { Failure.ErrorCode: nameof(ErrorCode.Precondition) } => StatusCode(428, result.Failure),
                { Failure.ErrorCode: nameof(ErrorCode.Expired) } => StatusCode(419, result.Failure),
                _ => StatusCode(403, result.Failure)
            };
        }

        /// <summary>
        /// 获取当前用户消息
        /// </summary>
        /// <response code="200">成功</response>
        [HttpGet("current/messages")]
        [ProducesResponseType(200)]
        public async Task<IActionResult> GetMessageList(
            [FromQuery] string subject,
            [FromQuery] string source,
            [FromQuery] DateTime? start,
            [FromQuery] DateTime? end,
            [FromQuery] bool? flag,
            [FromQuery] int? offset,
            [FromQuery] int? limit,
            [FromMiddleware] int session)
        {
            var items = await messageQueryService.GetList(session, subject, source, start, end, flag, offset, limit);
            if (offset.HasValue || limit.HasValue)
            {
                var total = await messageQueryService.GetCount(session, subject, source, start, end, flag);
                return StatusCode(200, new { items, total });
            }
            else
            {
                return StatusCode(200, new { items, total = items.Count() });
            }
        }

        /// <summary>
        /// 获取当前用户消息内容
        /// </summary>
        /// <response code="200">成功</response>
        [HttpGet("current/messages/{id}")]
        [ProducesResponseType(200)]
        public async Task<IActionResult> GetMessageItem(
            [FromRoute] int id,
            [FromMiddleware] int session)
        {
            var message = await messageQueryService.GetItem(session, id);
            return StatusCode(200, message);
        }

        /// <summary>
        /// 批量处理消息
        /// </summary>
        /// <response code="200">成功</response>
        /// <response code="405">方法不支持</response>
        [HttpPost("current/messages/batch")]
        [ProducesResponseType(200)]
        [ProducesResponseType(405)]
        [Log("批量操作系统消息", Data = ["batch"])]
        public async Task<IActionResult> BatchMessage(
            [FromBody] Batch<Message> batch,
            [FromMiddleware] int session)
        {
            return batch.Method switch
            {
                BatchMethod.Update => StatusCode(200, await messageCommandService.MarkMessage(session, batch.Data.Select(r => r.Id), batch.Data.First().Flag)),
                BatchMethod.Delete => StatusCode(200, await messageCommandService.DeleteMessage(session, batch.Data.Select(r => r.Id))),
                _ => StatusCode(405)
            };
        }

        #endregion

        #region 用户管理操作

        /// <summary>
        /// 获取角色列表
        /// </summary>
        /// <response code="200">成功</response>
        [HttpGet]
        [ProducesResponseType(200)]
        public async Task<IActionResult> GetList(
            [FromQuery] string name,
            [FromQuery] string account,
            [FromQuery] int? role,
            [FromQuery] string sort,
            [FromQuery] int? offset,
            [FromQuery] int? limit)
        {
            var items = await basicQueryService.GetUserList(name, account, role, sort, offset, limit);
            if (offset.HasValue || limit.HasValue)
            {
                var total = await basicQueryService.GetUserCount(name, account, role);
                return StatusCode(200, new { items, total });
            }
            else
            {
                return StatusCode(200, new { items, total = items.Count() });
            }
        }

        /// <summary>
        /// 创建用户
        /// </summary>
        /// <response code="201">成功</response>
        /// <response code="409">用户已存在</response>
        /// <response code="422">请求内容错误</response>
        [HttpPost, Menu(Menus.User)]
        [ProducesResponseType(201)]
        [ProducesResponseType(409)]
        [ProducesResponseType(422)]
        [Log("创建用户信息", Data = ["user"])]
        public async Task<IActionResult> Create(
            [FromBody] User user)
        {
            var result = await basicCommandService.CreateUser(user);
            return result switch
            {
                { Id: > 0 } => StatusCode(201, result.Id),
                { Failure.ErrorCode: nameof(ErrorCode.Conflict) } => StatusCode(409, result.Failure),
                _ => StatusCode(422, result.Failure)
            };
        }

        /// <summary>
        /// 修改用户
        /// </summary>
        /// <response code="200">成功</response>
        /// <response code="409">用户已存在</response>
        /// <response code="410">用户已删除</response>
        /// <response code="422">请求内容错误</response>
        [HttpPut("{id}"), Menu(Menus.User)]
        [ProducesResponseType(200)]
        [ProducesResponseType(409)]
        [ProducesResponseType(410)]
        [ProducesResponseType(422)]
        [Log("修改用户信息", Data = ["user"])]
        public async Task<IActionResult> Modify(
            [FromRoute] int id,
            [FromBody] User user)
        {
            user.Id = id;
            var result = await basicCommandService.ModifyUser(user);
            return result switch
            {
                { Success: true } => StatusCode(200),
                { Failure.ErrorCode: nameof(ErrorCode.Conflict) } => StatusCode(409, result.Failure),
                { Failure.ErrorCode: nameof(ErrorCode.Gone) } => StatusCode(410, result.Failure),
                _ => StatusCode(422, result.Failure)
            };
        }

        /// <summary>
        /// 批量处理用户
        /// </summary>
        /// <response code="200">成功</response>
        /// <response code="405">方法不支持</response>
        [HttpPost("batch"), Menu(Menus.User)]
        [ProducesResponseType(200)]
        [ProducesResponseType(405)]
        [Log("批量操作用户信息", Data = ["batch"])]
        public async Task<IActionResult> Batch(
            [FromBody] Batch<int> batch)
        {
            return batch.Method switch
            {
                BatchMethod.Delete => StatusCode(200, await basicCommandService.DeleteUser(batch.Data)),
                _ => StatusCode(405)
            };
        }

        /// <summary>
        /// 重置密码
        /// </summary>
        /// <response code="204">成功</response>
        /// <response code="410">角色已删除</response>
        /// <response code="422">请求内容错误</response>
        [HttpDelete("{id}/password"), Menu(Menus.User)]
        [ProducesResponseType(204)]
        [ProducesResponseType(410)]
        [ProducesResponseType(422)]
        [Log("重置用户密码")]
        public async Task<IActionResult> ResetPassword(
            [FromRoute] int id)
        {
            var result = await basicCommandService.ResetPassword(id);
            return result switch
            {
                { Success: true } => StatusCode(204),
                { Failure.ErrorCode: nameof(ErrorCode.Gone) } => StatusCode(410, result.Failure),
                _ => StatusCode(422, result.Failure)
            };
        }

        #endregion
    }
}
