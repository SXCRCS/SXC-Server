using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Kean.Domain.Device.algorithmKUn
{

    //算法中当前节点的定义   包括X，Y ，Z 方向 和当前点位 代表的意思  KKKKK
    public class Node
    {
        /// <summary>
        /// 坐标X,列   
        /// </summary>
        public int X { get; set; }
        /// <summary>
        /// 坐标Y，行
        /// </summary>
        public int Y { get; set; }
        /// <summary>
        /// 坐标Z,层
        /// </summary>
        public int Z { get; set; }

        /// <summary>
        /// 坐标点代表的实际意义， 是什么类型  路还是 货位。。。
        /// </summary>
        public MapCellState MCS { get; set; }

        /// <summary>
        /// 坐标点可连接的方向
        /// </summary>
        public MapEdgeDirect MED { get; set; }

        /// <summary>
        /// 算法 没有三维概念 层全默认写1  RTU场景需要整这
        /// </summary>
        /// <param name="x"></param>
        /// <param name="y"></param>
        /// <param name="z"></param>
        public Node(int x, int y, int z = 1)
        {
            //X是排
            X = x;
            //Y是列
            Y = y;
            Z = z;
        }

        public Node(float x, float y, float z = 1)
        {
            X = Convert.ToInt32(x);
            Y = Convert.ToInt32(y);
            Z = Convert.ToInt32(z);
        }

        public static Node operator +(Node a, Node b)
        {
            return new Node(a.X + b.X, a.Y + b.Y);
        }

        public static Node operator -(Node a, Node b)
        {
            return new Node(a.X - b.X, a.Y - b.Y);
        }

        public static Node operator -(Node a)
        {
            return new Node(0f - a.X, 0f - a.Y);
        }

        public static Node operator *(Node a, int d)
        {
            return new Node(a.X * d, a.Y * d);
        }

        public static Node operator *(int d, Node a)
        {
            return new Node(a.X * d, a.Y * d);
        }

        public static Node operator /(Node a, int d)
        {
            return new Node(a.X / d, a.Y / d);
        }

    }


    /// <summary>
    /// 定义地图中点位属性 
    /// </summary>
    public enum MapCellState
    {
        None = -1,        //不存在的点
        Wall = 0,        //墙
        Rode = 1,       //道路，所有车都可走,水平 垂直 direction
        Cell = 5,       //货位
    };


    //与运算算的 方向值
    /// <summary>
    /// 没有定义斜上斜下的场景
    /// </summary>
    public enum MapEdgeDirect
    {
        None = 0,  //孤岛
        R = 1,   //向右
        L = 2,   //向左
        U = 4,  //向上
        D = 8,  //向下
        RL = R + L,
        RU = R + U,
        RD = R + D,
        LU = L + U,
        LD = L + D,
        UD = U + D,

        RUD =R + U + D,
        RLU = R + L + U,
        RLD = R + L + D,
        LUD = L + U + D,
        RLUD = R + L + U + D,

    };
    public enum DefaultRoute
    {
        FirstRode = 0,    //优先走道路
        FirstCell = 1,    //优先走货位
        OnlyRode = 2    //只能走道路
    }
}

