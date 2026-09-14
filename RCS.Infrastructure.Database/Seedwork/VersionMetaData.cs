using FluentMigrator.Runner.VersionTableInfo;

namespace Kean.Infrastructure.Database
{
    /// <summary>
    /// 版本元数据
    /// </summary>
    public sealed class VersionMetaData : IVersionTableMetaData
    {
        /*
         * 实现 FluentMigrator.Runner.VersionTableInfo.IVersionTableMetaData.ApplicationContext 属性
         */
        public object ApplicationContext { get; set; }

        /*
         * 实现 FluentMigrator.Runner.VersionTableInfo.IVersionTableMetaData.SchemaName 属性
         */
        public string SchemaName => "";

        /*
         * 实现 FluentMigrator.Runner.VersionTableInfo.IVersionTableMetaData.TableName 属性
         */
        public string TableName => "__VERSION";

        /*
         * 实现 FluentMigrator.Runner.VersionTableInfo.IVersionTableMetaData.ColumnName 属性
         */
        public string ColumnName => "VERSION";

        /*
         * 实现 FluentMigrator.Runner.VersionTableInfo.IVersionTableMetaData.UniqueIndexName 属性
         */
        public string UniqueIndexName => "UK_VERSION";

        /*
         * 实现 FluentMigrator.Runner.VersionTableInfo.IVersionTableMetaData.AppliedOnColumnName 属性
         */
        public string AppliedOnColumnName => "APPLIED_ON";

        /*
         * 实现 FluentMigrator.Runner.VersionTableInfo.IVersionTableMetaData.DescriptionColumnName 属性
         */
        public string DescriptionColumnName => "DESCRIPTION";

        /*
         * 实现 FluentMigrator.Runner.VersionTableInfo.IVersionTableMetaData.OwnsSchema 属性
         */
        public bool OwnsSchema => true;

        /*
         * 实现 FluentMigrator.Runner.VersionTableInfo.IVersionTableMetaData.CreateWithPrimaryKey 属性
         */
        public bool CreateWithPrimaryKey => false;
    }
}
