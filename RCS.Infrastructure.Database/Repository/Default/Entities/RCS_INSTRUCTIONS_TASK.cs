using System;

namespace Kean.Infrastructure.Database.Repository.Default.Entities
{
    public class RCS_INSTRUCTIONS_TASK : IEntity
    {

        public long? Task_no { get; set; }


        public long? Relative_task_no { get; set; }


        public int? CommandType { get; set; }


        public int? task_kind { get; set; }


        public int? device_command_index{ get; set; }

        public int? status { get; set; }


        public int? instructions_level { get; set; }


        public int? rms_no { get; set; }


        public string remark { get; set; }


        public string Start_cell { get; set; }


        public string End_Cell { get; set; }


        public string locked_cell { get; set; }


        public string current_cell { get; set; }


        public int? orderIndex { get; set; }

        public int? instructions_no_send { get; set; }


        public int? send_count { get; set; }

        public string pallet_barcode { get; set; }

        //public string origin_pallet_barcode { get; set; }


        public DateTime? create_time { get; set; }

        public DateTime? send_time { get; set; }


        public string Cache_end_cell { get; set; }

        public string Cache_locked_cell { get; set; }

        public int? MoreThan20 { get; set; }

        public string real_cell { get; set; }

        public int? PLCTaskNo { get; set; }


        public string LastEndCell { get; set; }

    }


}
