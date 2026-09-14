using System;

namespace Kean.Infrastructure.Database.Repository.Default.Entities
{
    public class T_FORCECHANGELAYER : IEntity
    {
        /// <summary>
        /// 主键ID
        /// </summary>
        [Identifier(true)]
        public int VehicleNumberID { get; set; }

        public int ChangeLayerLocked { get; set; }

        public int LockedLift { get; set; }
    }


}
