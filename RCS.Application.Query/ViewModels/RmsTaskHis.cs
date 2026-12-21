using System;

namespace Kean.Application.Query.ViewModels
{
    /// <summary>
    /// 四向车工单历史视图（rms_tasks_his）
    /// </summary>
    public sealed class RmsTaskHis
    {
        /// <summary>工单号 Task_no</summary>
        public long TaskNo { get; set; }

        /// <summary>业务单号 Relative_task_no（-1 表示无关联业务单）</summary>
        public long RelativeTaskNo { get; set; }

        /// <summary>任务类型 task_kind：0 倒库 1 入库 2 出库 3 移库 4 站台移库 5 换层 97 开始充电 98 结束充电 99 前往充电 100 手工避让</summary>
        public int TaskKind { get; set; }

        /// <summary>优先级 task_level</summary>
        public int TaskLevel { get; set; }

        public int StartDevice { get; set; }

        public string StartCell { get; set; }

        public int EndDevice { get; set; }

        public string EndCell { get; set; }

        public string CurrentCell { get; set; }

        /// <summary>车号</summary>
        public int RmsNo { get; set; }

        public string PalletBarcode { get; set; }

        public string OriginPalletBarcode { get; set; }

        /// <summary>结束状态：999 完成，900 取消，901 人工完成</summary>
        public int Status { get; set; }

        public string Remark { get; set; }

        /// <summary>内核作业号（RMS-工单号）</summary>
        public string JobId { get; set; }

        public DateTime? CreateTime { get; set; }

        public DateTime? StartTime { get; set; }

        public DateTime? EndTime { get; set; }

        public DateTime UpdateTime { get; set; }
    }
}
