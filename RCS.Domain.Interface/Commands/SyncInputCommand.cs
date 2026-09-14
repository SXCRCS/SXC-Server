using FluentValidation;
using System;

namespace Kean.Domain.Interface.Commands
{
    /// <summary>
    /// 同步输入命令
    /// </summary>
    public class SyncInputCommand : CommandValidator<SyncInputCommand>, ICommand
    {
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
        /// 时间戳
        /// </summary>
        public DateTime Timestamp { get; set; }

        /// <summary>
        /// 验证项
        /// </summary>
        protected override void Validation()
        {
            RuleFor(r => r.Scope).NotEmpty().WithMessage(ErrorEnum.作用域不允许空);
            RuleFor(r => r.Function).NotEmpty().WithMessage(ErrorEnum.功能码不允许空);
        }

        /// <summary>
        /// 应答  用来接返回值
        /// </summary>
        [Output]
        public object Response { get; private set; }

        /// <summary>
        /// 命令日志
        /// </summary>
        CommandLogger ICommand.Log() =>
            new(DomainParameter.LogEventId, "同步输入接口：交互对象【{Scope}】，功能【{Function}】，唯一标识【{Unique}】。", Scope, Function, Unique);
    }
}
