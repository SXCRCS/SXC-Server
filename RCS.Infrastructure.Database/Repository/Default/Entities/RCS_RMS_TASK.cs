using System;

namespace Kean.Infrastructure.Database.Repository.Default.Entities
{
    public class RCS_RMS_TASK : IEntity
    {


        public long? Task_no { get; set; }


        public long? Relative_task_no { get; set; }


        public int? task_kind { get; set; }


        public int? task_level { get; set; }


        public int? Start_Device { get; set; }


        public string Start_cell { get; set; }


        public int? End_Device { get; set; }


        public string End_Cell { get; set; }


        public int? Rms_no { get; set; }


        public int? status { get; set; }

        public string current_cell { get; set; }

        public string remark { get; set; }


        public string pallet_barcode { get; set; }

        public string origin_pallet_barcode { get; set; }


        public int? battey { get; set; }


        public int? auto { get; set; }


        public int? hand_status { get; set; }


        public int? current_layer { get; set; }


        public int? br_back { get; set; }


        public DateTime? create_time { get; set; }

        public DateTime? start_time { get; set; }


        public DateTime? update_time { get; set; }


        public int? Start_Z { get; set; }

        public int? End_Z { get; set; }

        public int? Error_SplitStatus { get; set; }

        public int? CannelVehical { get; set; }

        public int? ChangerLayerLockedOut { get; set; }

        public int rms_status { get; set; }


        public int instructions_status { get; set; }
    }


}
