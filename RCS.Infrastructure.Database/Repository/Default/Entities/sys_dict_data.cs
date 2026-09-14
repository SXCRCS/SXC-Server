using System;

namespace Kean.Infrastructure.Database.Repository.Default.Entities
{
    //KUn  WCS 四向车对应字典 配置特殊属性Entity
    public class sys_dict_data : IEntity
    {
        /// <summary>
        /// 主键ID
        /// </summary>
        [Identifier(true)]
        public long Id { get; set; }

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

        /// <summary>
        ///排序
        /// </summary>
        public int order_no { get; set; }

        ///// <summary>
        ///// 例子KUn   [Computed] 特性 是用来标记这个属性不是存储在数据库中是通过视图或者内存记录的
        ///// </summary>
        //[Computed]
        //public int ERROR_DURATION { get; set; }

        /// <summary>
        /// 备注
        /// </summary>
        public string remark { get; set; }

        /// <summary>
        /// 状态
        /// </summary>
        public int status { get; set; }

        /// <summary>
        /// 创建时间
        /// </summary>
        public DateTime? create_time { get; set; }

        /// <summary>
        /// 更新时间
        /// </summary>
        public DateTime? update_time { get; set; }

       
    }


}
