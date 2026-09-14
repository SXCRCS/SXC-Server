using Microsoft.Extensions.Configuration;

namespace Kean.Presentation.Rest
{
    /// <summary>
    /// 配置文件来源
    /// </summary>
    public class ConfigurationSource(IConfiguration configuration) : IConfigurationSource
    {
        /*
         * 实现 Microsoft.Extensions.Configuration.IConfigurationSource.Build 方法
         */
        public IConfigurationProvider Build(IConfigurationBuilder builder) =>
            new ConfigurationProvider(configuration);
    }
}
