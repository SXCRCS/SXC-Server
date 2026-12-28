namespace Kean.Presentation.Rest
{
    /// <summary>
    /// 接口授权用到的菜单地址（与 T_SYS_MENU.MENU_PARAM 一致）
    /// </summary>
    public static class Menus
    {
        /// <summary>监控</summary>
        public const string Monitor = "/device/monitor";
        /// <summary>报警</summary>
        public const string Alarms = "/device/alarms";
        /// <summary>历史申请记录</summary>
        public const string ApplyHis = "/device/applyhis";
        /// <summary>历史任务记录</summary>
        public const string ControlHis = "/device/controlhis";
        /// <summary>四向车工单记录</summary>
        public const string RmsTaskHis = "/device/rmstaskhis";
        /// <summary>避让热点</summary>
        public const string Evasion = "/device/evasion";
        /// <summary>业务操作日志</summary>
        public const string UserOps = "/device/userops";
        /// <summary>四向车调度台</summary>
        public const string Dispatch = "/device/vtask";
        /// <summary>业务单据</summary>
        public const string Orders = "/device/vcontrol";
        /// <summary>路径状态（出入库通路）</summary>
        public const string DeviceRoute = "/device/deviceroute";
        /// <summary>车辆</summary>
        public const string Vehicles = "/device/vvehicles";
        /// <summary>设备指令</summary>
        public const string Instruction = "/device/instruction";
        /// <summary>用户管理</summary>
        public const string User = "/basic/user";
        /// <summary>角色管理</summary>
        public const string Role = "/basic/role";
        /// <summary>参数设置</summary>
        public const string Param = "/basic/param";
    }
}
