using Microsoft.Extensions.Configuration;

namespace Kean.Infrastructure.Hangfire
{
    /// <summary>
    /// Hangfire 配置信息
    /// </summary>
    internal static class HangfireConfiguration
    {
        private static IConfigurationSection _configurationSection;

        /// <summary>
        /// 加载配置
        /// </summary>
        /// <param name="configuration"></param>
        internal static void Load(IConfiguration configuration) => _configurationSection = configuration.GetSection("Hangfire");

        /// <summary>
        /// 获取配置
        /// </summary>
        internal static string Get(string key) => _configurationSection[key];
    }
}
