using System;

namespace Kean.Application.Query.ViewModels
{
    /// <summary>
    /// 设备信息视图
    /// </summary>
    public sealed class RmsTask
    {

        public long? TaskNo { get; set; }

       
        public long? RelativeTaskNo { get; set; }

     
        public int? taskKind { get; set; }

     
        public int? taskLevel { get; set; }

      
        public int? startDevice { get; set; }

     
        public string startCell { get; set; }

    
        public int? endDevice { get; set; }

       
        public string endCell { get; set; }

        
        public int? rmsNo { get; set; }

    
        public int? status { get; set; }

        public string currentCell { get; set; }

        public string remark { get; set; }


        public string palletBarcode { get; set; }

        public string origin_pallet_barcode { get; set; }


        public int? battey { get; set; }


        public int? auto { get; set; }


        public int? hand_status { get; set; }


        public int? currentLayer { get; set; }


        public int? brBack { get; set; }


        public DateTime? createTime { get; set; }

        public DateTime? startTime { get; set; }


        public DateTime? updateTime { get; set; }


        public int? startZ { get; set; }

        public int? endZ { get; set; }

        public int? errorSplitStatus { get; set; }

        public int? cannelVehical { get; set; }

        public int? ChangerLayerLockedOut { get; set; }


        public int rmsStatus { get; set; }

        public int Instructions_status { get; set; }
      

    }
}
