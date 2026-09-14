using Kean.Infrastructure.Database;
using System;

namespace Kean.Application.Query.ViewModels
{
    /// <summary>
    /// 路径视图
    /// Update KUn 3.0
    /// </summary>
    public sealed class VRote
    {

        /// <summary>
        /// ROUTE_ID
        /// </summary>
        public int ID { get; set; }


        /// <summary>
        /// ROUTE_START
        /// </summary>
        public string start { get; set; }

        /// <summary>
        /// ROUTE_END
        /// </summary>
        public string end { get; set; }

        /// <summary>
        /// ROUTE_FLAG
        /// </summary>
        public bool flag { get; set; }


        /// <summary>
        /// UPDATE_TIME
        /// </summary>
        public DateTime Time { get; set; }

    }
}
