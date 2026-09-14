namespace Kean.Domain.Identity
{
    /// <summary>
    /// 错误枚举
    /// </summary>
    public sealed class ErrorEnum
    {
        public const string 令牌不允许空 = "01001";
        public const string 连接码不允许空 = "01002";
        public const string 账号不允许空 = "01003";
        public const string 密码不允许空 = "01004";
        public const string 密码格式不正确 = "01005";
        public const string 密码已经初始化 = "01006";
        public const string 内容过大 = "01007";
        public const string 当前密码不允许空 = "01008";
        public const string 当前密码不正确 = "01009";
        public const string 新密码不允许空 = "01010";
        public const string 新密码格式不正确 = "01011";
        public const string URL不允许空 = "01012";
        public const string 用户密码初始化策略致导航异常中止 = "01013";
        public const string 用户密码过期策略致导航异常中止 = "01014";
        public const string 没有URL的访问权限 = "01015";
    }
}
