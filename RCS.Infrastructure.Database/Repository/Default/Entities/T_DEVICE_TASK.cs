using System;

namespace Kean.Infrastructure.Database.Repository.Default.Entities
{
    public class T_DEVICE_TASK : IEntity
    {
        /// <summary>
        /// 自增主键
        /// </summary>
        [Identifier(true)]
        public int TASK_ID { get; set; }

        /// <summary>
        /// 指令组
        /// </summary>
        public int TASK_GROUP { get; set; }

        /// <summary>
        /// 容器条码
        /// </summary>
        public string TASK_BARCODE { get; set; }

        /// <summary>
        /// 优先级
        /// </summary>
        public int TASK_LEVEL { get; set; }

        /// <summary>
        /// 指令顺序
        /// </summary>
        public int TASK_ORDER { get; set; }

        /// <summary>
        /// 指令类型
        /// </summary>
        public string TASK_TYPE { get; set; }

        /// <summary>
        /// 起点
        /// </summary>
        public string TASK_START { get; set; }

        /// <summary>
        /// 起点设备
        /// </summary>
        public string TASK_START_DEVICE { get; set; }

        /// <summary>
        /// 起点坐标
        /// </summary>
        public string TASK_START_COORD { get; set; }

        /// <summary>
        /// 终点
        /// </summary>
        public string TASK_END { get; set; }

        /// <summary>
        /// 终点设备
        /// </summary>
        public string TASK_END_DEVICE { get; set; }

        /// <summary>
        /// 终点坐标
        /// </summary>
        public string TASK_END_COORD { get; set; }

        /// <summary>
        /// 参数
        /// </summary>
        public string TASK_PARAMS { get; set; }

        /// <summary>
        /// 相关路径
        /// </summary>
        public int TASK_ROUTE { get; set; }

        /// <summary>
        /// 指令号
        /// </summary>
        public int TASK_NUMBER { get; set; }

        /// <summary>
        /// 生成时间
        /// </summary>
        public DateTime TASK_TIME { get; set; }

        /// <summary>
        /// 状态
        /// </summary>
        public string TASK_STATUS { get; set; }

        /// <summary>
        /// 错误信息
        /// </summary>
        public string TASK_ERROR { get; set; }

        /// <summary>
        /// 下达时间
        /// </summary>
        public DateTime? START_TIME { get; set; }

        /// <summary>
        /// 完成时间
        /// </summary>
        public DateTime? END_TIME { get; set; }

        /// <summary>
        /// 创建时间
        /// </summary>
        public DateTime CREATE_TIME { get; set; }

        /// <summary>
        /// 更新时间
        /// </summary>
        public DateTime UPDATE_TIME { get; set; }


        /// <summary>
        /// 指令索引
        /// </summary>
        public int INSTRUCTIONS_NO { get; set; }

        /// <summary>
        /// 对应PLC的设备号
        /// </summary>
        public int DEVICE_INDEX { get; set; }

        /// <summary>
        /// 命令字
        /// </summary>
        public int DEVICE_COMMAND_INDEX { get; set; }


        /// <summary>
        /// 提前检测
        /// </summary>
        public string AHEAD_DETECT { get; set; }


        /// <summary>
        /// 发送次数
        /// </summary>
        public int SEND_COUNT { get; set; }


        /// <summary>
        /// 提示备注
        /// </summary>
        public string REMARK { get; set; }

        /// <summary>
        /// 托盘当前位置
        /// </summary>
        public string CURRENT_LOCATION { get; set; }

      



    }
}
