using Esteira.Application.Entregas.Rollback;
using Esteira.Data.Common.Persistence;
using Esteira.Domain.Entregas;
using Microsoft.EntityFrameworkCore;

namespace Esteira.Data.Entregas
{
    // E6.3: escrita do RollbackDoProjeto (EsteiraContext; o SaveChanges é do IUnitOfWork). O índice único filtrado (um rollback não encerrado por
    // Projeto) sobe no SaveChanges como ViolacaoDeUnicidadeException, que o handler traduz em 409.
    public sealed class RollbackRepositorio(EsteiraContext contexto) : IRollbackRepositorio
    {
        public async Task AdicionarAsync(RollbackDoProjetoEntity rollback, CancellationToken cancellationToken = default)
            => await contexto.Set<RollbackDoProjetoEntity>().AddAsync(rollback, cancellationToken);

        public Task<RollbackDoProjetoEntity?> ObterAbertoDoProjetoAsync(long projetoId, CancellationToken cancellationToken = default)
            => contexto.Set<RollbackDoProjetoEntity>().Where(r => r.ProjetoId == projetoId && r.EncerradoEm == null)
                // O que trava vem primeiro; entre os concluídos, o mais novo.
                .OrderBy(r => r.Estado == EstadoDoRollback.Concluido).ThenByDescending(r => r.Id)
                .FirstOrDefaultAsync(cancellationToken);

        public async Task<IReadOnlyList<FluxoEntity>> ListarFluxosDoProjetoAsync(long projetoId, CancellationToken cancellationToken = default)
            => await contexto.Set<FluxoEntity>()
                .Include(f => f.Fatias)
                .Include(f => f.Etapas)
                .AsSplitQuery()
                .Where(f => f.ProjetoId == projetoId)
                .OrderBy(f => f.Id)
                .ToListAsync(cancellationToken);
    }
}
