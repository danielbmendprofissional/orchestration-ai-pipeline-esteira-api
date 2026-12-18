using Esteira.Application.Entregas.Cancelamento;
using Esteira.Data.Common.Persistence;
using Esteira.Domain.Entregas;
using Microsoft.EntityFrameworkCore;

namespace Esteira.Data.Entregas
{
    // E6.2: escrita do CancelamentoDeFatia (EsteiraContext; o SaveChanges é do IUnitOfWork). O índice único FluxoId+CodigoFatia garante um registro por Fatia do Fluxo.
    public sealed class CancelamentoDeFatiaRepositorio(EsteiraContext contexto) : ICancelamentoDeFatiaRepositorio
    {
        public async Task AdicionarAsync(CancelamentoDeFatiaEntity cancelamento, CancellationToken cancellationToken = default)
            => await contexto.Set<CancelamentoDeFatiaEntity>().AddAsync(cancelamento, cancellationToken);

        public async Task<IReadOnlyList<string>> CodigosAbertosAsync(long aplicacaoId, IReadOnlyCollection<string> codigos, CancellationToken cancellationToken = default)
            => await contexto.Set<CancelamentoDeFatiaEntity>().AsNoTracking()
                .Where(c => c.AplicacaoId == aplicacaoId && codigos.Contains(c.CodigoFatia) && c.Destino == DestinoDoCodigo.Reverter)
                .Select(c => c.CodigoFatia).Distinct().ToListAsync(cancellationToken);
    }
}
