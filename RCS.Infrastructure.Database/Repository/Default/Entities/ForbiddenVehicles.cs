using System;

namespace Kean.Infrastructure.Database.Repository.Default.Entities
{
    public class ForbiddenVehicles : IEntity
    {

        /// <summary>
        /// 字典类型ID
        /// </summary>
        public long dict_type_id { get; set; }

        /// <summary>
        /// 值
        /// </summary>
        public string value { get; set; }

        /// <summary>
        /// 编码
        /// </summary>
        public string code { get; set; }

    }
}
