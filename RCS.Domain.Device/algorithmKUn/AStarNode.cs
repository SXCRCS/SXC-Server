using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Kean.Domain.Device.algorithmKUn
{
    public class AStarNode :Node
    {
        /// <summary>
        /// Update KUn 4.0 增加有货属性
        /// </summary>
        public bool HasGoods { get; set; }
        /// <summary>
        /// 初始化构造方法给的方向应该给None MapEdgeDirect ed = MapEdgeDirect.RLUD
        ///初始化瞎几把写的  用了默认参数特性  
        /// </summary>
        /// <param name="x"></param>
        /// <param name="y"></param>
        /// <param name="cs"></param>
        /// <param name="ed"></param>
        public AStarNode(int x, int y, MapCellState cs, MapEdgeDirect ed = MapEdgeDirect.RLUD, bool hasGoods = false) : base(x, y)
        {
            //货位状态
            MCS = cs;
            //货位的方向
            MED = ed;
            //邻节点
            Neighbors = new List<AStarNode>();
            //经节点到起点的距离
            //初始化使得节点的代价都为无穷大  算法计算最优路径的时候 不断地找寻最优路径 值就会变小
            //GScore代表从起点到当前节点的实际代价
            GScore = double.MaxValue;
            //f=g+h
            //FScore代表从起点经过当前节点到达目标节点的预估总代价
            FScore = double.MaxValue;
            HasGoods = hasGoods; //Update KUn 4.0 有货无货
        }
        /// <summary>
        /// 相邻节点，需要提前将地图中所有Node的相邻Node都添加好
        /// </summary>
        public List<AStarNode> Neighbors { get; set; }
        /// <summary>
        /// 当前Node到起点的实际距离
        /// </summary>
        public double GScore { get; set; }
        /// <summary>
        /// 当前Node的总距离，GScore + Heuristic
        /// </summary>
        public double FScore { get; set; }
        /// <summary>
        /// 当前Node到终点的估计距离，通常可选择曼哈顿距离，对角距离，欧几里得距离
        /// </summary>
        public double Heuristic { get; set; }

        public AStarNode Parent { get; set; }



        /// <summary>
        /// 启发函数之h(X)
        /// </summary>
        public double GetHeuristic(AStarNode targetNode)
        {
            double num = Math.Abs(X - targetNode.X);
            double num2 = Math.Abs(Y - targetNode.Y);
            return num + num2;
        }


        /// <summary>
        /// 获取实际的代价，根据实际情况，来更改这个方法的计算公式  
        /// 欧几里得
        /// </summary>
        public double GetCost(AStarNode neighborNode)
        {
            double num = Math.Abs(X - neighborNode.X);
            double num2 = Math.Abs(Y - neighborNode.Y);
            return Math.Sqrt(num * num + num2 * num2);
        }

        /// <summary>
        /// 优先走货位的代价，轨道比货位的代价高
        /// </summary>
        public double GetCost2(AStarNode neighborNode)
        {
            if (MCS == MapCellState.Rode)
            {

            }
            return 0;
        }


    }
}
