namespace Kean.Application.Query.ViewModels
{
    /// <summary>
    /// 扫码申请历史视图
    /// </summary>
    public sealed class VIOControlApplyHis
    {
        public int applyId { get; set; }

        public string createTime { get; set; }

        public string device { get; set; }

        public string barcode { get; set; }

        public string type { get; set; }

        public string warehouse { get; set; }

        public string weight { get; set; }

        public string size { get; set; }
    }
}
