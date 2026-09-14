using Kean.Infrastructure.Database;
using System;

namespace Kean.Application.Query.ViewModels
{
    /// <summary>
    /// 设备信息视图
    /// </summary>
    public sealed class V_ChargeStationStatus
    {
        /// <summary>
        /// 主键ID
        /// </summary>
        [Identifier(true)]
        public int DeviceId { get; set; }

        /// WCS货位编码
        /// </summary>
        public string deviceName { get; set; }

        /// <summary>
        /// WMS货位编码
        /// </summary>
        public int DEVCEDISABLE { get; set; }

        /// <summary>
        /// rms货位编码（坐标）对应rms的排列层
        /// </summary>
        public string deviceType { get; set; }
    }
}
