using System;

namespace Kean.Application.Query.ViewModels
{
    /// <summary>
    /// 设备信息视图
    /// </summary>
    public sealed class V_RCSInstruction
    {

        public long? TaskNo { get; set; }


        public long? RelativeTaskNo { get; set; }


        public int? CommandType { get; set; }


        public int? taskTind { get; set; }


        public int? devicecCmmandIndex { get; set; }

        public int? Status { get; set; }


        public int? instructionsLevel { get; set; }


        public int? rmsNo { get; set; }


        public string Remark { get; set; }


        public string startCell { get; set; }


        public string endCell { get; set; }


        public string lockedCell { get; set; }


        public string currentCell { get; set; }


        public int? orderIndex { get; set; }

        public int? instructionsNoSend { get; set; }


        public int? sendCount { get; set; }

        public string palletBarcode { get; set; }

        //public string originPalletBarcode { get; set; }


        public DateTime? createTime { get; set; }

        public DateTime? sendTime { get; set; }


        public string cacheEndCell { get; set; }

        public string cacheLockedCell { get; set; }

        public int? moreThan20 { get; set; }

        public string realCell { get; set; }

        public int? PLCTaskNo { get; set; }

        public string lastEndCell { get; set; }
    }
}
