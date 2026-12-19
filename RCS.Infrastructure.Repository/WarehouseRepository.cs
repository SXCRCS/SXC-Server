using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Kean.Infrastructure.Repository
{
    /// <summary>
    /// 库房仓库
    /// </summary>
    public class WarehouseRepository(
        IDefaultDb database // 默认数据库
    ) : Domain.Device.Repositories.IWarehouseRepository
    {
        /*
         * 实现 Kean.Domain.Device.Repositories.IWarehouseRepository.GetDeviceCode 方法
         */
        public async Task<KeyValuePair<string, string>> GetDeviceCode(string id)
        {
            //货位 截取货位第一个
            if (new Regex("^\\d{2}-\\d{2}-\\d{2}$").IsMatch(id))
            {
                // 如果id是货位坐标，则返回：
                var laneway = $"18{id[..2]}";//巷道设备号 = 18 + 两位层号（1 层 1801、11 层 1811）
                return new(id, laneway);
            }
            else
            {
                // 如果id是站台，则返回：
                return new(id, id);
            }
        }
    }
}
