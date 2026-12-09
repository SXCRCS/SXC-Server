namespace Kean.Domain.Kernel
{
    /// <summary>
    /// 错误枚举
    /// shk：内核领域错误码段 10xxx（与 App 00xxx、Identity 01xxx、Message 02xxx、Basic 03xxx、Interface 04xxx、Device 09xxx 错开）；
    /// shk：命令校验与处理器在线 E 补齐时按需追加【迁移方案§2.3.3】
    /// </summary>
    public sealed class ErrorEnum
    {
        public const string 内核未启动 = "10001";
        public const string 车辆不允许空 = "10002";
        public const string 目标格不合法 = "10003";
        public const string 请求号不允许空 = "10004";
        public const string 内核拒绝 = "10005";
        // shk：启动命令校验：启动者为空【迁移方案§2.3.12 E-1】
        public const string 启动者不允许空 = "10006";
    }
}
