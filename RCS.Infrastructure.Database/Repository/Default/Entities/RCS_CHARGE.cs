using System;

namespace Kean.Infrastructure.Database.Repository.Default.Entities
{
    //KUn  WCS 四向车对应的货位表Entity
    public class RCS_CHARGE : IEntity
    {
        /// <summary>
        /// 主键ID
        /// </summary>
        [Identifier(true)]
        public int DeviceId { get; set; }

        /// WCS货位编码
        /// </summary>
        public string device_name { get; set; }

        /// <summary>
        /// WMS货位编码
        /// </summary>
        public int DEVCE_DISABLE { get; set; }

        /// <summary>
        /// rms货位编码（坐标）对应rms的排列层
        /// </summary>
        public string deviceType { get; set; }

    }


}
