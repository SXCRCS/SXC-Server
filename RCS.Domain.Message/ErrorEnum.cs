namespace Kean.Domain.Message
{
    /// <summary>
    /// 错误枚举
    /// </summary>
    public sealed class ErrorEnum
    {
        public const string 令牌不允许空 = "02001";
        public const string 连接码不允许空 = "02002";
        public const string 主题不允许为空 = "02003";
        public const string 目标不允许为空 = "02004";
        public const string 无法发送消息 = "02005";
        public const string 消息ID不合法 = "02006";
    }
}
