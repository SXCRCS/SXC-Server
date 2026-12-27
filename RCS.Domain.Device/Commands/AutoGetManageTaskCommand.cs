using Newtonsoft.Json.Linq;

namespace Kean.Domain.Device.Commands
{
    /// <summary>
    /// 获取任务  向WCS Task 表中增加任务
    ///  1.命令类的定义  命令模式（Command Pattern）是一种行为设计模式  将请求封装为一个对象 即命令类
    ///  2.命令类的作用 封装请求参数 ： 将执行某个操作所需的所有参数打包到一个对象中  
    ///  3.解耦调用者与参与者  命令的发送者 比如控制器 无需知道具体业务逻辑  只需要传递命令对象
    ///  4.方便后续扩展  DTO的写法data transfer Object   JavaBean类似   就是定义get和set属性在这
    ///  MediatR 框架
    /// </summary>
    public class AutoGetManageTaskCommand : ICommand
    {
        /// <summary>
        /// 要取的这条四向车指令；空 = 第一条命令，只取清单。跟着命令走，死锁重做时还是同一张
        /// </summary>
        public JObject Parameter { get; internal set; }

        /// <summary>
        /// 下一条命令：取清单时就全部排好，这一张出错也能接着做下一张
        /// </summary>
        [Output]
        public AutoGetManageTaskCommand Next { get; internal set; }
        /// <summary>
        /// 命令日志
        /// </summary>
        CommandLogger ICommand.Log() =>
            Parameter == null ? null : new(DomainParameter.LogEventId, "针对任务 #{Task} 生成指令。", Parameter.Value<int>("Id"));
    }
}
