using FluentValidation;
using MediatR;

namespace Kean.Domain
{
    /// <summary>
    /// 表示命令
    /// </summary>
    public interface ICommand : IRequest
    {
        /// <summary>
        /// 命令日志
        /// </summary>
        internal protected CommandLogger Log() => null;


        internal protected void Validation(IValidator validator) { }

    }
}
