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
        Task<int> SaveChangesAsync();
        
    }
}
