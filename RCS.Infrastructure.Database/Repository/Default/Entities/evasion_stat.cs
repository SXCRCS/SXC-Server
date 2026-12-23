using System;

namespace Kean.Infrastructure.Database.Repository.Default.Entities
{
    /// <summary>
    /// 避让统计：每个路段每天一行（当天启停过软单向的分两行）
    /// </summary>
    public class evasion_stat : IEntity
    {
        [Identifier(true)]
        public long stat_id { get; set; }
        public string site_id { get; set; }
        public DateTime stat_date { get; set; }
        /// <summary>路段编号 = 段里最小的全局格号</summary>
        public int segment_cell { get; set; }
        public bool one_way { get; set; }
        /// <summary>路段两头的格码</summary>
        public string from_code { get; set; }
        public string to_code { get; set; }
        public int evades { get; set; }
        /// <summary>退让耽误的秒数：从开始退到接着去原终点</summary>
        public double delay_seconds { get; set; }
        /// <summary>停等秒数：有路线，停下来等别的车</summary>
        public double hold_seconds { get; set; }
        /// <summary>排队秒数：没有路线，等路空出来</summary>
        public double queue_seconds { get; set; }
        public int head_on { get; set; }
        /// <summary>附近没有空位可退的次数</summary>
        public int no_spot { get; set; }
        /// <summary>往格号变大的方向经过的车次</summary>
        public int forward_count { get; set; }
        public int backward_count { get; set; }
        /// <summary>系统的建议，格式见 SegmentDay.Advice</summary>
        public string advice { get; set; }
    }
}
