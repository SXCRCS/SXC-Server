namespace Kean.Domain.Device
{
    /// <summary>
    /// 错误枚举
    /// </summary>
    public sealed class ErrorEnum
    {
        public const string 连接不允许空 = "09001";
        public const string 设备不允许空 = "09002";
        public const string 没有可用路径 = "09003";
        public const string 未生成任何指令 = "09004";
        public const string 设备未启用 = "09005";
        public const string 设备不空闲 = "09006";
        public const string 设备已预约 = "09007";
        public const string 设备状态不合法 = "09008";
        public const string 对向指令冲突 = "09009";
        public const string 数据写入失败 = "09010";
        public const string 数据读取失败 = "09011";
        public const string 指令类型不允许空 = "09012";
        public const string 设备不存在 = "09013";
        public const string 目标设备不存在 = "09014";
        public const string 起点设备不存在 = "09015";
        public const string 指令不存在 = "09015";
        public const string 指令状态不合法 = "09016";
        public const string 标识不允许空 = "09017";
        public const string 任务号不允许空 = "09018";
        public const string 四向车号不存在 = "09019";
        public const string 四向车存在换层任务 = "09020";
        public const string 四向车起点或终点坐标不正确 = "09021";
        public const string 四向车更换楼层和当前楼层一致 = "09022";
        public const string 当前任务类型不允许修改步骤 = "09023";
        public const string 修改错误危险操作会导致撞车 = "09024";
        public const string 状态未改变 = "09025";
        public const string 申请选点失败 = "09026";
        public const string ElevatorSend4 = "09027";
        public const string 有货光电未遮挡 = "09028";
        public const string 允许取货 = "09029";
        public const string 允许放货 = "09030";
        public const string 等待安迈分配货位中 = "09031";
        public const string 提升机未上报入车完成 = "09032";
        public const string 允许AGV取放 = "09033";
        public const string 内核管理车辆不支持该人工操作 = "09034";
        public const string 内核人工命令未执行 = "09035";
    }
}
