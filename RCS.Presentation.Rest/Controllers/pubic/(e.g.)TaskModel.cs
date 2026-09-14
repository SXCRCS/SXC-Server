using System.Threading;
using System.Threading.Tasks;

namespace Kean.Presentation.Rest.Controllers.Public
{





    public class UpdateTaskPointBack
    {
        public string taskId { get; set; }
        public string locationGroup { get; set; } = "";
        public string pointCode { get; set; }
        public string msgTime { get; set; } = "";
    }

    public class UpdateStationMode
    {
        public string stationNode { get; set; }
        public int inOutModel { get; set; }
        public string msgTime { get; set; } = "";
    }



    public class AGVStatus
    {
        public int code { get; set; }
        public string msg { get; set; }
        public DataSB data { get; set; }
    }

    public class DataSB
    {
        public string taskId { get; set; }
    }




    public class ReceiveModel
    {
        public string groupId { get; set; }
        public string msgTime { get; set; }
        public string externalOrderNo { get; set; } = "";
        public string region { get; set; } = "";
        public int priority { get; set; } = 0;
        public Tasks[] tasks { get; set; }
    }

    public class Tasks
    {
        /// <summary>
        /// 任务ID
        /// </summary>
        public string taskId { get; set; }
        public string externalOrderNo { get; set; } = "";
        /// <summary>
        /// 任务类型
        /// </summary>
        public int taskType { get; set; }

        public string modelProcess { get; set; } = "";
        public string whArea { get; set; } = "H111";


        /// <summary>
        /// 任务起点
        /// </summary>
        public string startNode { get; set; }
        public string startLaneway { get; set; } = "";
        public int startRow { get; set; }= 0;
        public int startColumn { get; set; } = 0;  
        public int startLayer { get; set; } = 0;
        public int startDepth { get; set; } = 0;
        public string startGroup { get; set; } = "";

        /// <summary>
        /// 任务终点
        /// </summary>
        public string endNode { get; set; }
        public string endLaneway { get; set; } = "";
        public int endRow { get; set; } = 0;
        public int endColumn { get; set; } = 0;
        public int endLayer { get; set; } = 0;
        public int endDepth { get; set; } = 0;
        public string endGroup { get; set; } = "";
        public string unpackingRoomCode { get; set; } = "";
        public string unpackingRoomWhLocationCode { get; set; } = "";
        public int carryType { get; set; } = 0;
        /// <summary>
        /// 容器条码
        /// </summary>
        public string containerCode { get; set; } = "";
        /// <summary>
        /// 物料编码
        /// </summary>
        public string materialCode { get; set; } = "";
        /// <summary>
        /// 物料名称
        /// </summary>
        public string materialName { get; set; } = "";
        /// <summary>
        /// 物料类型
        /// </summary>
        public string materialType { get; set; } = "";

        /// <summary>
        /// 批次号
        /// </summary>
        public string batchNo { get; set; } = "";
        public string referTag { get; set; } = "";
        public string supplierBatchNo { get; set; } = "";

        public string containerSize { get; set; } = "";

        public string feedingPort { get; set; } = "";
        public double qty { get; set; } = double.MaxValue;
        public int isPick { get; set; } = 0;
        public LotInfo[] lotInfo { get; set; }
    }


    public class LotInfo
    {
        public string lotID { get; set; } = "";
        public string materialCode { get; set; } = "";
        public string materialName { get; set; } = "";
        public string batchNo { get; set; } = "";
        public string referTag { get; set; } = "";
        public string supplierBatchNo { get; set; } = "";
        public double qty { get; set; } = 0;
    }


    public class ReceiveModelReturn
    {
        public int code { get; set; }
        public string msg { get; set; }
        public object data { get; set; }
    }
    public class RateLimiter
    {
        private readonly int _maxTokens;
        private int _currentTokens;
        private readonly Timer _timer;

        public RateLimiter(int qps)
        {
            _maxTokens = qps;
            _currentTokens = qps;
            _timer = new Timer(RefreshTokens, null, 1000, 1000);
        }

        public bool TryAcquire()
        {
            return Interlocked.Decrement(ref _currentTokens) >= 0;
        }

        private void RefreshTokens(object state)
        {
            Interlocked.Exchange(ref _currentTokens, _maxTokens);
        }
    }



    public class CancelTask
    {
        public string taskId { get; set; }
        public string msgTime { get; set; } = "";
    }



    public class ChangePriority
    {
        public string taskId { get; set; }
        public int priority { get; set; }
        public string msgTime { get; set; } = "";
    }




    public class GetStationStatusM
    {
        public string taskId { get; set; } = "";
        public int pickPut { get; set; }
        public string containerCode { get; set; } = "";
        public string childContainerCode { get; set; } = "";
        public string toStation { get; set; }
        public string whArea { get; set; } = "H111";
        public bool isReshaping { get; set; } = false;
        public int cargoType { get; set; } = 0;
    }


    public class ReturnAGV
    {
        public int code { get; set; }
        public string msg { get; set; }
        public object data { get; set; }
    }

    public class Data
    {
        public string taskId { get; set; }
        public int putStatus { get; set; }
    }

    public class SubmitAgvStatus
    {
        public string taskId { get; set; } = "";
        public string toStation { get; set; } = "";
       
        public int agvTaskStatus { get; set; }

        public string whArea { get; set; } = "";
    }


    public class SubmitAgvStatusRe
    {
        public int code { get; set; }
        public string msg { get; set; }
        public Data1 data { get; set; }
    }

    public class Data1
    {
        public string taskId { get; set; }
    }

}
