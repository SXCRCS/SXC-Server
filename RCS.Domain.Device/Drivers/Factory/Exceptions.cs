using System;

namespace Kean.Domain.Device.Drivers
{
    /// <summary>
    /// 发送指令异常
    /// </summary>
    public sealed class SendingInstructionException(string message) : Exception(message) { }
}
