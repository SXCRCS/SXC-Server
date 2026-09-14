namespace Kean.Infrastructure.Database.Repository.Wms.Entities
{
    public class IO_CONTROL_ROUTE : IEntity
    {
        [Identifier]
        public int CONTROL_ROUTE_ID { get; set; }

        public int CONTROL_ROUTE_TYPE { get; set; }

        public string CONTROL_ROUTE_CODE { get; set; }

        public string CONTROL_ROUTE_NAME { get; set; }

        public string START_DEVICE { get; set; }

        public string END_DEVICE { get; set; }

        public int CONTROL_ROUTE_STATUS { get; set; }

        public string CONTROL_ROUTE_REMARK { get; set; }
    }
}
