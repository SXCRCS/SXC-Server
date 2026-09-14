using Kean.Domain.Device.Enums;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;

namespace Kean.Domain.Device.Models
{
    public class Case
    {
        /// <summary>
        /// 获取信息
        /// </summary>
        public string Message { get; private set; }

        /// <summary>
        /// 条件判断
        /// </summary>
        /// <param name="condition">条件</param>
        /// <param name="message">信息</param>
        public bool When(bool condition, string message)
        {
            if (condition)
            {
                Message = message;
                return true;
            }
            else
            {
                Message = null;
                return false;
            }
        }
    }
}
