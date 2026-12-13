using Esteira.Data.Common.Persistence;
using Esteira.Domain.Entregas;
using Microsoft.EntityFrameworkCore;

namespace Esteira.Data.Entregas
{
    // Escrita das Notas (EsteiraContext). A unicidade (FluxoId, CodigoFatia) é o índice único; a violação sobe no SaveChanges do UnitOfWork.
    public sealed class NotasRepositorio(EsteiraContext contexto) : INotasRepositorio
    {
        public async Task<IReadOnlyList<NotaDeEntregaEntity>> ListarDoFluxoAsync(long fluxoId, CancellationToken cancellationToken = default)
            => await contexto.Set<NotaDeEntregaEntity>().Where(n => n.FluxoId == fluxoId).OrderBy(n => n.Id).ToListAsync(cancellationToken);

        public Task<NotaDeEntregaEntity?> ObterPorCodigoAsync(long fluxoId, string codigoFatia, CancellationToken cancellationToken = default)
            => contexto.Set<NotaDeEntregaEntity>().FirstOrDefaultAsync(n => n.FluxoId == fluxoId && n.CodigoFatia == codigoFatia.Trim().ToUpperInvariant(), cancellationToken);

        public async Task AdicionarAsync(NotaDeEntregaEntity nota, CancellationToken cancellationToken = default)
            => await contexto.Set<NotaDeEntregaEntity>().AddAsync(nota, cancellationToken);
    }
}
