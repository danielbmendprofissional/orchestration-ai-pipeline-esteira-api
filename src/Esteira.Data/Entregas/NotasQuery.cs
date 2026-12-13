using Esteira.Application.Entregas.Notas;
using Esteira.Data.Common.Persistence;
using Esteira.Domain.Entregas;
using Microsoft.EntityFrameworkCore;

namespace Esteira.Data.Entregas
{
    // Leitura das Notas (EsteiraReadContext, sem tracking): na ordem de criação (a da geração, que segue a das Fatias do Fluxo).
    public sealed class NotasQuery(EsteiraReadContext contexto) : INotasQuery
    {
        public async Task<NotasLidas> ObterAsync(long fluxoId, CancellationToken cancellationToken = default)
        {
            var notas = await contexto.Set<NotaDeEntregaEntity>().Where(n => n.FluxoId == fluxoId).OrderBy(n => n.Id).ToListAsync(cancellationToken);
            var insumo = await contexto.Set<InsumoDasNotasEntity>().FirstOrDefaultAsync(i => i.FluxoId == fluxoId, cancellationToken);
            return new NotasLidas(notas, insumo);
        }
    }
}
