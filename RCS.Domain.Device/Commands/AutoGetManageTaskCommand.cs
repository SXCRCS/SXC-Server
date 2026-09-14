using Newtonsoft.Json.Linq;
using System.Collections.Generic;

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
        /// 任务队列 FIFO（先进先出） 
        /// </summary>
        private Queue<JObject>  Queue { get; set; }

        /// <summary>
        /// 注解 自动化的输出参数
        /// </summary>
        [Output]
        public JObject Parameter { get; private set; }

        /// <summary>
        /// 下一条命令
        /// </summary>
        [Output]
        public AutoGetManageTaskCommand Next { get; private set; }
        /// <summary>
        /// 命令日志
        /// </summary>
        CommandLogger ICommand.Log() =>
            Queue == null ? null : new(DomainParameter.LogEventId, "针对任务 #{Task} 生成指令。", Parameter.Value<int>("Id"));
    }
}
