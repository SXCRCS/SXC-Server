using Kean.Domain.Device.Enums;
using Kean.Infrastructure.Database;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;

namespace Kean.Domain.Device.Models
{
    public class RmsChangeLayer
    {
        /// <summary>
        /// 主键ID
        /// </summary>
        [Identifier(true)]
        public int VehicleNumberID { get; set; }

        public int ChangeLayerLocked { get; set;}

        public int LockedLift { get; set;}
    }
}
