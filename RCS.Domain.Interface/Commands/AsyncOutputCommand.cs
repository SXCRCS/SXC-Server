using FluentValidation;
using Kean.Domain.Interface.Enums;
using Kean.Domain.Interface.Models;
using System;
using System.Collections.Generic;

namespace Kean.Domain.Interface.Commands
{
    /// <summary>
    /// 异步输出命令
    /// </summary>
    public class AsyncOutputCommand : CommandValidator<AsyncOutputCommand>, ICommand
    {
        /// <summary>
        /// 状态
        /// </summary>
        public AsyncState State { get; set; }

        /// <summary>
        /// 标识
        /// </summary>
        public int? Id { get; set; }

        /// <summary>
        /// 作用域
        /// </summary>
        public string Scope { get; set; }

        /// <summary>
        /// 功能码
        /// </summary>
        public string Function { get; set; }

        /// <summary>
        /// 唯一标识
        /// </summary>
        public string Unique { get; set; }

        /// <summary>
        /// 数据
        /// </summary>
        public object Data { get; set; }

        /// <summary>
        /// 完整报文
        /// </summary>
        public string Message { get; set; }

        /// <summary>
        /// 执行记数
        /// </summary>
        public int? Executed { get; set; }

        /// <summary>
        /// 结果
        /// </summary>
        public bool? Result { get; set; }

        /// <summary>
        /// 备注
        /// </summary>
        public string Remark { get; set; }

        /// <summary>
        /// 时间戳
        /// </summary>
        public DateTime Timestamp { get; set; }

        /// <summary>
        /// 超时时间（毫秒）
        /// </summary>
        public int? Timeout { get; set; }

        /// <summary>
        /// 验证项
        /// </summary>
        protected override void Validation()
        {
            RuleFor(r => r.Id).NotEmpty().When(r => r.State == AsyncState.Executing || r.State == AsyncState.Executed).WithMessage(ErrorEnum.标识不允许空);
            RuleFor(r => r.Scope).NotEmpty().When(r => r.State == AsyncState.Initializing || r.State == AsyncState.Executing || r.State == AsyncState.Executed).WithMessage(ErrorEnum.作用域不允许空);
            RuleFor(r => r.Function).NotEmpty().When(r => r.State == AsyncState.Initializing || r.State == AsyncState.Executing || r.State == AsyncState.Executed).WithMessage(ErrorEnum.功能码不允许空);
        }

        /// <summary>
        /// 异步队列
        /// </summary>
        [Output]
        public IEnumerable<Protocol> Queue { get; private set; }

        /// <summary>
        /// 命令日志
        /// </summary>
        CommandLogger ICommand.Log() =>
            State switch
            {
                AsyncState.Initializing => new(DomainParameter.LogEventId, "初始化异步输出接口：交互对象【{Scope}】，功能【{Function}】，唯一标识【{Unique}】。", Scope, Function, Unique),
                AsyncState.Executing => new(DomainParameter.LogEventId, "处理异步输出接口：交互对象【{Scope}】，功能【{Function}】，唯一标识【{Unique}】。", Scope, Function, Unique),
                _ => null
            };
    }
}
