using Google.Protobuf.WellKnownTypes;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Kean.Domain.Device.States
{
    public class GuidS
        (
          ILogger<GuidS> _logger
        )
    {
        /// <summary>
        /// 生成标准格式的GUID
        /// </summary>
        /// <returns>36位带连字符的GUID字符串</returns>
        public string GenerateGuid()
        {

            return Guid.NewGuid().ToString();
        }

        /// <summary>
        /// 生成不带连字符的GUID
        /// </summary>
        /// <returns>32位无连字符的GUID字符串</returns>
        public string GenerateGuidWithoutHyphens()
        {
            _logger.LogInformation(1, "GenerateGuidWithoutHyphens****生成唯一Guid***"+ Guid.NewGuid().ToString("N"));
            return Guid.NewGuid().ToString("N");
        }

    }
}   
