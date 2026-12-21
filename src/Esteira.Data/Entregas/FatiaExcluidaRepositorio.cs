using Esteira.Data.Common.Persistence;
using Esteira.Domain.Entregas;
using Microsoft.EntityFrameworkCore;

namespace Esteira.Data.Entregas
{
    // E8: escrita da FatiaExcluida (EsteiraContext). A violação do índice único sobe no SaveChanges do UnitOfWork, nunca aqui.
    public sealed class FatiaExcluidaRepositorio(EsteiraContext contexto) : IFatiaExcluidaRepositorio
    {
        public Task<FatiaExcluidaEntity?> ObterAsync(long aplicacaoId, string codigoFatia, CancellationToken cancellationToken = default)
        {
            var codigo = codigoFatia.Trim().ToUpperInvariant();
            return contexto.Set<FatiaExcluidaEntity>().FirstOrDefaultAsync(f => f.AplicacaoId == aplicacaoId && f.CodigoFatia == codigo, cancellationToken);
        }

        public async Task<IReadOnlyList<FatiaExcluidaEntity>> ListarDaAplicacaoAsync(long aplicacaoId, CancellationToken cancellationToken = default)
            => await contexto.Set<FatiaExcluidaEntity>().Where(f => f.AplicacaoId == aplicacaoId).OrderBy(f => f.CodigoFatia).ToListAsync(cancellationToken);

        public async Task AdicionarAsync(FatiaExcluidaEntity exclusao, CancellationToken cancellationToken = default)
            => await contexto.Set<FatiaExcluidaEntity>().AddAsync(exclusao, cancellationToken);
    }
}
