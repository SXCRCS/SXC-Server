using AutoMapper;
using Kean.Domain.Interface.Models;
using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Kean.Infrastructure.Repository
{
    /// <summary>
    /// 控制仓库
    /// </summary>
    public class InterfaceRepository(
        IMapper mapper,     // 模型映射
        IDefaultDb database // 默认数据库
    ) : Domain.Interface.Repositories.IInterfaceRepository
    {
        /*
         * 实现 Kean.Domain.Interface.Repositories.IInterfaceRepository.GetInputs 方法
         */
        public async Task<IEnumerable<Protocol>> GetInputs(string scope, string function)
        {
            var schema = database.From<T_INF_INPUT>();
            if (scope != null)
            {
                schema = schema.Where(i => i.INPUT_SOURCE == scope);
            }
            if (function != null)
            {
                schema = schema.Where(i => i.INPUT_FUNC == function);
            }
            return mapper.Map<IEnumerable<Protocol>>(await schema.Select());
        }

        /*
         * 实现 Kean.Domain.Interface.Repositories.IInterfaceRepository.CreateInput 方法
         */
        public async Task<int> CreateInput(Protocol protocol)
        {
            var entity = mapper.Map<T_INF_INPUT>(protocol);
            entity.UPDATE_TIME = entity.CREATE_TIME = DateTime.Now;
            var id = await database.From<T_INF_INPUT>().Add(entity);
            return Convert.ToInt32(id);
        }

        /*
         * 实现 Kean.Domain.Interface.Repositories.IInterfaceRepository.UpdateInput 方法
         */
        public async Task UpdateInput(int id, int count)
        {
            await database.From<T_INF_INPUT>()
                .Where(i => i.INPUT_ID == id)
                .Update(new
                {
                    EXEC_COUNT = count,
                    UPDATE_TIME = DateTime.Now
                });
        }

        /*
         * 实现 Kean.Domain.Interface.Repositories.IInterfaceRepository.RemoveInput 方法
         */
        public async Task RemoveInput(int id)
        {
            await database.From<T_INF_INPUT>()
                .Where(i => i.INPUT_ID == id)
                .Delete();
        }

        /*
         * 实现 Kean.Domain.Interface.Repositories.IInterfaceRepository.GetOutputs 方法
         */
        public async Task<IEnumerable<Protocol>> GetOutputs(string scope, string function)
        {
            var schema = database.From<T_INF_OUTPUT>();
            if (scope != null)
            {
                schema = schema.Where(i => i.OUTPUT_TARGET == scope);
            }
            if (function != null)
            {
                schema = schema.Where(i => i.OUTPUT_FUNC == function);
            }
            return mapper.Map<IEnumerable<Protocol>>(await schema.Select());
        }

        /*
         * 实现 Kean.Domain.Interface.Repositories.IInterfaceRepository.CreateOutput 方法
         */
        public async Task<int> CreateOutput(Protocol protocol)
        {
            var entity = mapper.Map<T_INF_OUTPUT>(protocol);
            entity.UPDATE_TIME = entity.CREATE_TIME = DateTime.Now;
            var id = await database.From<T_INF_OUTPUT>().Add(entity);
            return Convert.ToInt32(id);
        }

        /*
         * 实现 Kean.Domain.Interface.Repositories.IInterfaceRepository.UpdateOutput 方法
         */
        public async Task UpdateOutput(int id, int count)
        {
            await database.From<T_INF_OUTPUT>()
                .Where(i => i.OUTPUT_ID == id)
                .Update(new
                {
                    EXEC_COUNT = count,
                    UPDATE_TIME = DateTime.Now
                });
        }

        /*
         * 实现 Kean.Domain.Interface.Repositories.IInterfaceRepository.RemoveOutput 方法
         */
        public async Task RemoveOutput(int id)
        {
            await database.From<T_INF_OUTPUT>()
                .Where(i => i.OUTPUT_ID == id)
                .Delete();
        }

        /*
         * 实现 Kean.Domain.Interface.Repositories.IInterfaceRepository.WriteLog 方法
         */
        public async Task WriteLog(Protocol protocol)
        {
            try
            {
                var entity = mapper.Map<T_INF_HIS>(protocol);
                entity.UPDATE_TIME = entity.CREATE_TIME = DateTime.Now;
                await database.From<T_INF_HIS>().Add(entity);
            }
            catch (Exception ex)
            {

                throw;
            }
            
        }
    }
}
