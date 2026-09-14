using Newtonsoft.Json.Linq;
using System.Collections.Generic;

namespace Kean.Domain.Device.Commands
{
    /// <summary>
    ///   DTO的写法data transfer Object   JavaBean类似   就是定义get和set属性在这
    ///  MediatR 框架
    ///  安全门
    /// </summary>
    public class AutoSafeDoorCommand : ICommand
    {
        /// <summary>
        /// 任务队列 FIFO（先进先出） 
        /// </summary>
        private Queue<JObject>  Queue { get; set; }

    }
}
