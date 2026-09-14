using System.Collections.Generic;
using System.Threading.Tasks;

namespace Kean.Domain.Device.Repositories
{
    /// <summary>
    /// 表示库房仓库
    /// </summary>
    public interface IWarehouseRepository
    {
        /// <summary>
        /// 获取设备信息
        /// </summary>
        /// <param name="id">标识</param>
        /// <returns>编码 + 设备号</returns>
        Task<KeyValuePair<string, string>> GetDeviceCode(string id);
    }
}
