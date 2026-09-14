using Microsoft.Data.SqlClient;
using Npgsql;
using System;

namespace Kean.Infrastructure.Database
{
    /// <summary>
    /// 死锁
    /// </summary>
    public sealed class Deadlock
    {
        /// <summary>
        /// 断言是否为死锁异常
        /// </summary>
        /// <param name="exception">异常</param>
        /// <returns>如果是死锁异常，为 True，否则为 False</returns>
        public static bool Assert(Exception exception) => exception switch
        {
            null => false,
            SqlException { Number: 60 or 1205 or 1213 } => true,
            PostgresException { SqlState: "40P01" } => true,
            _ => Assert(exception.InnerException)
        };
    }
}

