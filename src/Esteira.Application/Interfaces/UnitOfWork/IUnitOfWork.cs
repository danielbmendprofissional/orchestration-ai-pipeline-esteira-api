using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Esteira.Application.Interfaces.UnitOfWork
{
    public interface IUnitOfWork
    {  
        Task BeginTransactionAsync();
        Task CommitAsync();
        Task RollbackAsync();
        // Depois do rollback o EF ainda rastreia o que foi desfeito: quem vai gravar de novo no mesmo escopo descarta antes e relê.
        void DescartarRastreamento();
        // Depois de um SaveChanges que falhou: solta só as entidades dadas (e a mensagem de outbox que cita o PublicId delas), sem soltar o que o chamador ainda segura nem as demais mensagens.
        void Descartar(params object[] entidades);
        Task<int> SaveChangesAsync();
        
    }
}
