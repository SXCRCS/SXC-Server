using System;
using System.Collections.Generic;

namespace Kean.Domain
{
    /// <summary>
    /// 仓库异常
    /// </summary>
    /// <param name="message">异常信息</param>
    /// <param name="member">成员信息</param>
    public sealed class RepositoryException(string message, KeyValuePair<string, object> member) : Exception(message)
    {
        /// <summary>
        /// 成员信息
        /// </summary>
        public KeyValuePair<string, object> Member { get; set; } = member;
    }
}
