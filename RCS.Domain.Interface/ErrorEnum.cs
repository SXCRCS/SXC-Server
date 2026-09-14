namespace Kean.Domain.Interface
{
    /// <summary>
    /// 错误枚举
    /// </summary>
    public sealed class ErrorEnum
    {
        public const string 作用域不允许空 = "04001";
        public const string 功能码不允许空 = "04002";
        public const string 标识不允许空 = "04003";
        public const string 调用WMS接口失败 = "04004";
        public const string 调用WCS接口失败 = "04005";
        public const string 调用安迈接口失败 = "04006";
        public const string 调用安迈接口返回异常 = "04007";
    }
}
