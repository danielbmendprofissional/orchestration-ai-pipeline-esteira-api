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
        // Depois de um SaveChanges que falhou: solta só o que estava por inserir (a Ação e a mensagem de outbox que perderam a corrida),
        // sem soltar as entidades que o chamador ainda segura. Quem não sabe filtrar (wrappers de teste) cai no descarte total.
        void DescartarNovos() => DescartarRastreamento();
        Task<int> SaveChangesAsync();
        
    }
}
