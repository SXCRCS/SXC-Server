using System;

namespace Kean.Infrastructure.Database.Repository.Default.Migrations
{
    /// <summary>
    /// 内核告警结构化列迁移：vehicle_alarm 加稳定告警标识 code 与结构化参数 params_json（前端按 code + params_json 渲染多语言，message 保留中文兜底）。
    /// 幂等内联 SQL，只加可空列；仅支持 SqlServer（与 Version_004 同一写法）
    /// </summary>
    [FluentMigrator.Migration(5, "内核告警结构化标识与参数列")]
    [FluentMigrator.Tags("Default")]
    public sealed class Version_005 : Migration
    {
        public override void Up()
        {
            var sqlServer = IfDatabase("SqlServer").Execute;
            sqlServer.Sql(@"
IF COL_LENGTH(N'dbo.vehicle_alarm', N'code') IS NULL
    ALTER TABLE dbo.vehicle_alarm ADD code VARCHAR(64) NULL;
IF COL_LENGTH(N'dbo.vehicle_alarm', N'params_json') IS NULL
    ALTER TABLE dbo.vehicle_alarm ADD params_json NVARCHAR(MAX) NULL;
");
            IfDatabase(t => !t.StartsWith("SqlServer", StringComparison.OrdinalIgnoreCase)).Execute.WithConnection((_, _) =>
                throw new NotSupportedException("Version_005（内核告警结构化标识与参数列）只支持 SqlServer，当前库类型不支持"));
        }
    }
}
