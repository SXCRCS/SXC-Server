using FluentMigrator;
using System;
using System.Collections.Generic;
using System.Reflection;

namespace Kean.Infrastructure.Database
{
    /// <summary>
    /// 迁移程序
    /// </summary>
    public abstract class Migration : ForwardOnlyMigration
    {
        private readonly string _embeddedPath;

        /// <summary>
        /// 构造函数
        /// </summary>
        protected Migration()
        {
            var type = GetType();
            var database = type.GetCustomAttribute<TagsAttribute>()?.TagNames[0] ?? throw new Exception("未标记 Tag");
            _embeddedPath = $"{type.Assembly.GetName().Name}.Repository.{database}.Migrations.Scripts";
        }

        /// <summary>
        /// 执行脚本
        /// </summary>
        /// <param name="scripts">脚本文件名</param>
        protected void ExecuteScripts(params string[] scripts)
        {
            foreach (var databaseType in new Dictionary<string, string[]>()
            {
                ["SqlServer"] = ["SqlServer"],
                ["Oracle"] = ["Oracle"],
                ["MySql"] = ["MySql", "MariaDB"],
                ["PostgreSQL"] = ["PostgreSQL", "PostgreSQL92"]
            })
            {
                var execute = IfDatabase(databaseType.Value).Execute;
                foreach (var script in scripts)
                {
                    execute.EmbeddedScript($"{_embeddedPath}.{databaseType.Key}.{script}");
                }
            }
        }
    }
}
