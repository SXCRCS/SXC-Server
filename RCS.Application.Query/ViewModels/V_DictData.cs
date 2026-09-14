using Kean.Infrastructure.Database;
using System;

namespace Kean.Application.Query.ViewModels
{
    /// <summary>
    /// 设备信息视图
    /// </summary>
    public sealed class V_DictData
    {
        /// <summary>
        /// 字典类型ID
        /// </summary>
        public long dictTypeId { get; set; }

        /// <summary>
        /// 值
        /// </summary>
        public string Value { get; set; }

        /// <summary>
        /// 编码
        /// </summary>
        public string Code { get; set; }
    }
}
