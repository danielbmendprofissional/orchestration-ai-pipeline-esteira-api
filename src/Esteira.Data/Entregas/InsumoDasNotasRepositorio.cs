using Esteira.Data.Common.Persistence;
using Esteira.Domain.Entregas;
using Microsoft.EntityFrameworkCore;

namespace Esteira.Data.Entregas
{
    // Escrita do insumo das Notas (EsteiraContext). Um por Fluxo: a unicidade é o índice único em FluxoId; a violação sobe no
    // SaveChanges do UnitOfWork (ViolacaoDeUnicidadeException) e o chamador refaz como substituição.
    public sealed class InsumoDasNotasRepositorio(EsteiraContext contexto) : IInsumoDasNotasRepositorio
    {
        public Task<InsumoDasNotasEntity?> ObterAsync(long fluxoId, CancellationToken cancellationToken = default)
            => contexto.Set<InsumoDasNotasEntity>().FirstOrDefaultAsync(i => i.FluxoId == fluxoId, cancellationToken);

        public async Task AdicionarAsync(InsumoDasNotasEntity insumo, CancellationToken cancellationToken = default)
            => await contexto.Set<InsumoDasNotasEntity>().AddAsync(insumo, cancellationToken);

        public void DescartarPendentes()
        {
            foreach (var entrada in contexto.ChangeTracker.Entries<InsumoDasNotasEntity>().ToList())
            {
                // Solta o insumo do rastreio: a próxima tentativa o relê do banco (já com o do vencedor) e refaz a substituição.
                entrada.State = EntityState.Detached;
            }
        }
    }
}
