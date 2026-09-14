using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Kean.Domain.Device.States
{
    /// <summary>
    /// 初始化加载内存状态的表
    /// </summary>
    public class MDeviceModify
    {

        int _devindex;
        /// <summary>
        /// 设备唯一索引
        /// </summary>
        public int DeviceIndex
        {
            get { return _devindex; }
            set { _devindex = value; }
        }
        /// <summary>
        ///当前锁
        /// </summary>
        string _CheackLocked;
        public string CheackLocked
        {

            get { return _CheackLocked; }
            set { _CheackLocked = value; }

        }
    }

}
