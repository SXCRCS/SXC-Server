using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Kean.Domain.Device.algorithmKUn
{

    /// <summary>
    /// 制作地图  
    /// </summary>
    public class AStarAlgorithmMapp
    {
        private int _width;
        private int _height;
        private Object _lock;

        //Update KUn 4.0 新增个货位有货没货
        private bool[,] goodsState;
        //存所有可用节点  - 加的是货位状态 
        //赋值X，Y 映射对应的状态
        private MapCellState[,] mapNodeArray;
        //增加所有的货位带方向的
        private MapEdgeDirect[,] mapEdgeArray;

        #region 构造函数 
        /// <summary>
        /// 2.初始化所有点位  初始化赋值
        /// </summary>
        /// <param name="max_X"></param>
        /// <param name="max_Y"></param>
        public AStarAlgorithmMapp(int max_X, int max_Y)
        {
            _lock = new();
            //x,y是货位的实际坐标长度，从1开始，但数组是从0,开始
            _width = max_X + 1;
            _height = max_Y + 1;
            lock (_lock)
            {
                mapNodeArray = new MapCellState[_width, _height];
                for (int x = 0; x < _width; x++)
                    for (int y = 0; y < _height; y++)
                        mapNodeArray[x, y] = MapCellState.Wall;

                mapEdgeArray = new MapEdgeDirect[_width, _height];
                for (int x = 0; x < _width; x++)
                    for (int y = 0; y < _height; y++)
                        mapEdgeArray[x, y] = MapEdgeDirect.None;


                // Update KUn 4.0 初始化有货状态数组，默认 false
                goodsState = new bool[_width, _height];
                for (int x = 0; x < _width; x++)
                    for (int y = 0; y < _height; y++)
                        goodsState[x, y] = false;


            }
        }
        /// <summary>
        /// 预留想法，初始化就把真实属性赋值了  
        /// </summary>
        /// <param name="max_X"></param>
        /// <param name="max_Y"></param>
        /// <param name="state"></param>
        public AStarAlgorithmMapp(int max_X, int max_Y, int[,] state)
        {
            _lock = new();
            //x,y是货位的实际坐标长度，从1开始，但数组是从0,开始
            _width = max_X + 1;
            _height = max_Y + 1;
            lock (_lock)
            {
                mapNodeArray = new MapCellState[_width, _height];
                for (int x = 0; x < _width; x++)
                    for (int y = 0; y < _height; y++)
                        mapNodeArray[x, y] = (MapCellState)state[x, y];

                mapEdgeArray = new MapEdgeDirect[_width, _height];
                for (int x = 0; x < _width; x++)
                    for (int y = 0; y < _height; y++)
                        mapEdgeArray[x, y] = MapEdgeDirect.None;
            }
        }

        #endregion
        public void Reset()
        {
            // Update KUn 200
            lock (_lock)
            {
                for (int x = 0; x < _width; x++)
                {
                    for (int y = 0; y < _height; y++)
                    {
                        mapNodeArray[x, y] = MapCellState.Wall;
                        mapEdgeArray[x, y] = MapEdgeDirect.None;
                        goodsState[x, y] = false;
                    }
                }
            }
        }
        /// <summary>
        /// 地图的宽
        /// </summary>
        public int GetMapWidth()
        {
            return mapNodeArray.GetLength(0);
        }
        /// <summary>
        /// 地图的长
        /// </summary>
        public int GetMapHeight()
        {
            return mapNodeArray.GetLength(1);
        }

        public MapCellState[,] GetAllNodeState()
        {
            return mapNodeArray;
        }
        /// <summary>
        /// 取出带方点位
        /// </summary>
        /// <returns></returns>
        public MapEdgeDirect[,] GetAllNodeEdge()
        {
            return mapEdgeArray;
        }



        #region 判断给出的坐标是否在地图中
        public bool CheckNodeInMap(int x, int y)
        {
            if (x < 0 || y < 0)
            {
                return false;
            }
            if (x >= GetMapWidth() || y >= GetMapHeight())
            {
                return false;
            }
            return true;
        }
        public bool CheckNodeInMap(Node n)
        {
            return CheckNodeInMap(n.X, n.Y);
        }
        public bool CheckNodeInMap(float x, float y)
        {
            return CheckNodeInMap(Convert.ToInt32(x), Convert.ToInt32(y));
        }
        #endregion

        #region 设置地图某一点的数据
        /// <summary>
        /// 1.更改地图中某一点的数据，X 横坐标，y纵坐标。
        /// 检查了是否在地图中
        /// </summary>
        public bool SetMappNodeState(int x, int y, MapCellState state)
        {
            if (CheckNodeInMap(x, y) == false)
            {
                return false;
            }
            //得加锁 
            lock (_lock)
            {
                mapNodeArray[x, y] = state;
            }
            return true;
        }
        /// <summary>
        /// 更改地图中某一点的数据，X 横坐标，y纵坐标。检查了是否在地图中
        /// </summary>
        public bool SetMappNodeState(Node n, MapCellState state)
        {
            return SetMappNodeState(n.X, n.Y, state);
        }
        /// <summary>
        /// 更改地图中某一点的数据，X 横坐标，y纵坐标。检查了是否在地图中 Update KUn 4.0
        /// </summary>
        public bool SetMappNodeState(AStarNode n)
        {
            //return SetMappNodeState(n.X, n.Y, n.MCS);
            // 1. 设置节点类型（道路/货位/墙）
            bool result = SetMappNodeState(n.X, n.Y, n.MCS);

            // 2. 同步有货状态（如果是货位则记录，非货位也可以记录，但无意义）
            if (result && n.MCS == MapCellState.Cell)  // 只有货位才需要标记有货/无货
            {
                SetGoodsState(n.X, n.Y, n.HasGoods);
            }
            // 如果道路也想记录（比如道路永远无货），可以省略或显式设为 false
            else if (result && n.MCS == MapCellState.Rode)
            {
                // 道路默认无货，可忽略
                // 也可调用 SetGoodsState(n.X, n.Y, false); 但没必要
            }
            return result;
        }
        /// <summary>
        /// 更改地图中某一点的数据，X 横坐标，y纵坐标。检查了是否在地图中
        /// </summary>
        public bool SetMappNodeState(float x, float y, MapCellState state)
        {
            return SetMappNodeState(Convert.ToInt32(x), Convert.ToInt32(y), state);
        }


        /// <summary>
        /// 为了快速映射点位属性 赋值用的
        /// </summary>
        /// <param name="nodes"></param>
        /// <returns></returns>
        public bool SetMappNodeState(List<AStarNode> nodes)
        {
            foreach (var node in nodes)
            {
                SetMappNodeState(node);
            }
            return true;
        }

        #endregion


        #region 获取地图某一点的数据

        public MapCellState GetMappNodeState(int x, int y)
        {
            if (CheckNodeInMap(x, y) == false)
            {
                return MapCellState.None;
            }
            return mapNodeArray[x, y];
        }
        public MapCellState GetMappNodeState(float x, float y)
        {
            return GetMappNodeState(Convert.ToInt32(x), Convert.ToInt32(y));
        }
       

        public MapCellState GetMappNodeState(Node n)
        {
            return GetMappNodeState(n.X, n.Y);
        }
        #endregion


        /// <summary>
        /// 4.获取所有刚刚设置好的轨道或货位的节点，返回AStarNode格式
        /// </summary>
        /// <returns></returns>
        public List<AStarNode> GetAllRoadAndCellNode()
        {
            List<AStarNode> temp = new();
            //每次先制作地图时候就赋值了
            MapCellState[,] map = GetAllNodeState();
            int height = GetMapHeight();
            int width = GetMapWidth();
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    if (map[x, y] == MapCellState.None || map[x, y] == MapCellState.Wall)
                    {
                        continue;
                    }


                    AStarNode node1 = new(x, y, map[x, y]);
                   // AStarNode node1 = new(x, y, map[x, y], edge); // 传入方向
                    temp.Add(node1);

                }
            }
            return temp;
        }
        /// <summary>
        /// 设置某个坐标的有货状态
        /// </summary>
        public bool SetGoodsState(int x, int y, bool hasGoods)
        {
            if (!CheckNodeInMap(x, y)) return false;
            lock (_lock)
            {
                goodsState[x, y] = hasGoods;
            }
            return true;
        }

        /// <summary>
        /// 获取某个坐标的有货状态
        /// </summary>
        public bool GetGoodsState(int x, int y)
        {
            if (!CheckNodeInMap(x, y)) return false;
            return goodsState[x, y];
        }
        public void SetGoodsState(List<AStarNode> nodes)
        {
            foreach (var node in nodes)
            {
                SetGoodsState(node.X, node.Y, node.HasGoods);
            }
        }

        #region 设置地图某一点的边
        /// <summary>
        /// 更改地图中某一点的边，X 横坐标，y纵坐标。检查了是否在地图中
        /// 预留升级版  可控制方向属性增加得
        /// </summary>
        public bool SetMappNodeEdge(int x, int y, bool up = true, bool down = true, bool left = true, bool right = true)
        {
            if (CheckNodeInMap(x, y) == false)
            {
                return false;
            }
            MapEdgeDirect edge = MapEdgeDirect.None;
            if (up)
            {
                edge = (int)edge + MapEdgeDirect.U;
            }
            if (down)
            {
                edge = (int)edge + MapEdgeDirect.D;
            }
            if (left)
            {
                edge = (int)edge + MapEdgeDirect.L;
            }
            if (right)
            {
                edge = (int)edge + MapEdgeDirect.R;
            }
            lock (_lock)
            {
                mapEdgeArray[x, y] = edge;
            }
            return true;
        }
        /// <summary>
        /// 更改地图中某一点的边，X 横坐标，y纵坐标。检查了是否在地图中
        /// </summary>
        public bool SetMappNodeEdge(int x, int y, MapEdgeDirect edge)
        {
            if (CheckNodeInMap(x, y) == false)
            {
                return false;
            }
            lock (_lock)
            {
                mapEdgeArray[x, y] = edge;
            }
            return true;
        }
        /// <summary>
        /// 更改地图中某一点的边，X 横坐标，y纵坐标。检查了是否在地图中
        /// </summary>
        public bool SetMappNodeEdge(Node n, MapEdgeDirect state)
        {
            return SetMappNodeEdge(n.X, n.Y, state);
        }
        /// <summary>
        /// 更改地图中某一点的边，X 横坐标，y纵坐标。检查了是否在地图中
        /// </summary>
        public bool SetMappNodeEdge(float x, float y, MapEdgeDirect state)
        {
            return SetMappNodeEdge(Convert.ToInt32(x), Convert.ToInt32(y), state);
        }
        /// <summary>
        /// 更改地图中某一点的边，X 横坐标，y纵坐标。检查了是否在地图中
        /// </summary>
        public bool SetMappNodeEdge(AStarNode n)
        {
            return SetMappNodeEdge(n.X, n.Y, n.MED);
        }
        /// <summary>
        /// 更改地图中某一点的边，X 横坐标，y纵坐标。检查了是否在地图中
        /// </summary>
        public bool SetMappNodeEdge(List<AStarNode> nodes)
        {
            foreach (var node in nodes)
            {
                SetMappNodeEdge(node);
            }
            return true;
        }
        #endregion

        #region 获取地图某一点的边



       /// <summary>
       /// 没用
       /// </summary>
       /// <param name="x"></param>
       /// <param name="y"></param>
       /// <returns></returns>
        public MapEdgeDirect GetMappNodeEdge(int x, int y)
        {
            if (CheckNodeInMap(x, y) == false)
            {
                return MapEdgeDirect.None;
            }
            return mapEdgeArray[x, y];
        }

        /// <summary>
        /// 没用
        /// 
        /// </summary>
        /// <param name="x"></param>
        /// <param name="y"></param>
        /// <returns></returns>
        public MapEdgeDirect GetMappNodeEdge(float x, float y)
        {
            return GetMappNodeEdge(Convert.ToInt32(x), Convert.ToInt32(y));
        }


        /// <summary>
        /// 没用
        /// </summary>
        /// <param name="n"></param>
        /// <returns></returns>
        public MapEdgeDirect GetMappNodeEdge(Node n)
        {
            return GetMappNodeEdge(n.X, n.Y);
        }
        #endregion

        #region  多锁一点算法

        /// <summary>
        /// 获取线段的所有点,终点再多加一个点（有方向的，始终是从起点到终点）  （注释多加一个点这个思路  之前是担心车走过）
        /// 预留了多加一个点的功能 担心后续车走过  但是预留的点这功能要是启用就要考虑地图 加锁 多锁定区域 影响别的地方选车
        /// directXAnotherOne = true,X 方向多加一个点
        /// directYAnotherOne = true,Y 方向多加一个点
        /// </summary>
        public  List<Node> GetLineAllNodes(Node start, Node end, bool directXAnotherOne = true, bool directYAnotherOne = true)
        {
            List<Node> allNodes = new();
            int x, y;

            if (start.X == end.X)
            {
                if (start.Y <= end.Y)
                {
                    for (int i = start.Y; i <= end.Y; i++)
                    {
                        x = start.X;
                        y = i;
                        allNodes.Add(new Node(x, y));
                    }
                    //对应方向多增加一个点位  Y 列方向 是向右的
                    if (directYAnotherOne == true)
                    {
                        //终点的外侧多锁定一个位置，不需要考虑超出地图，在真正添加的时候，会判断这个点是否存在
                        allNodes.Add(new Node(start.X, end.Y + 1));
                    }
                }
                else
                {
                    for (int i = start.Y; i >= end.Y; i--)
                    {
                        x = start.X;
                        y = i;
                        allNodes.Add(new Node(x, y));
                    }

                    if (directYAnotherOne == true)
                    {
                        //终点的外侧多锁定一个位置，不需要考虑超出地图，在真正添加的时候，会判断这个点是否存在
                        allNodes.Add(new Node(start.X, end.Y - 1));
                    }
                }
            }
            else if (start.Y == end.Y)
            {
                if (start.X <= end.X)
                {
                    for (int i = start.X; i <= end.X; i++)
                    {
                        x = i;
                        y = start.Y;
                        allNodes.Add(new Node(x, y));
                    }
                    if (directXAnotherOne == true)
                    {
                        //终点的外侧多锁定一个位置，不需要考虑超出地图，在真正添加的时候，会判断这个点是否存在
                        allNodes.Add(new Node(end.X + 1, start.Y));
                    }
                }
                else
                {
                    for (int i = start.X; i >= end.X; i--)
                    {
                        x = i;
                        y = start.Y;
                        allNodes.Add(new Node(x, y));
                    }
                    if (directXAnotherOne == true)
                    {
                        //终点的外侧多锁定一个位置，不需要考虑超出地图，在真正添加的时候，会判断这个点是否存在
                        allNodes.Add(new Node(end.X - 1, start.Y));
                    }
                }
            }
            return allNodes;
        }

        /// <summary>
        /// 获取某个点，周围扩展所有的点 
        /// length = 1, length 表示扩展的长度
        /// </summary>
        public static List<Node> GetAroundNodes(Node start, int length = 1)
        {
            List<Node> allNodes = new();

            if (length > 0)
            {
                for (int i = 0; i < length; i++)
                {
                    allNodes.Add(new Node(start.X, start.Y + i));
                    allNodes.Add(new Node(start.X, start.Y - i));
                    allNodes.Add(new Node(start.X + i, start.Y));
                    allNodes.Add(new Node(start.X - i, start.Y));
                }
            }

            return allNodes;
        }

        /// <summary>
        /// 检测所有点是否可用。不检测起点，默认起点位置是被当前车辆占用
        /// </summary>
        public bool CheckNodesIsIdle(List<Node> nodes, bool checkFirst = false)
        {
            foreach (var node in nodes)
            {

                if (node == nodes.First())
                {
                    if (checkFirst == false)
                    {
                        continue;
                    }
                }
                int cellState = Convert.ToInt32(GetMappNodeState(node));
                if (cellState >= 10 || cellState <= 0)
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>
        /// 某辆车锁定某些点位（不检测起点，默认起点位置是被当前车辆占用的）
        /// </summary>
        public bool LineNodesSetToSomeCarSelected(List<Node> nodes, MapCellState state, bool checkFirst = false)
        {

            if (Convert.ToInt32(state) < 10 || Convert.ToInt32(state) >= 100)
            {
                return false;
            }
            if (CheckNodesIsIdle(nodes, checkFirst) == true)
            {
                return false;
            }
            //这里不应该加这个锁，在SetMappValue中也加了这个锁
            lock (_lock)
            {
                foreach (var node in nodes)
                {
                    SetMappNodeState(node, state);
                }
            }
            return true;
        }
        #endregion
    }
}
