using Esteira.Data.Common.Persistence;
using Esteira.Domain.Entregas;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Esteira.Data.Entregas
{
    public sealed class ContencaoEmProducaoRepositorio(EsteiraContext contexto) : IContencaoEmProducaoRepositorio
    {
        public async Task<IReadOnlyList<ContencaoEmProducaoEntity>> ListarAsync(IReadOnlyCollection<string> shasEmProducao, CancellationToken cancellationToken = default)
            => await contexto.Set<ContencaoEmProducaoEntity>().AsNoTracking().Where(c => shasEmProducao.Contains(c.ShaEmProducao)).ToListAsync(cancellationToken);

        public async Task GravarAsync(IReadOnlyCollection<ContencaoEmProducaoEntity> novas, CancellationToken cancellationToken = default)
        {
            contexto.Set<ContencaoEmProducaoEntity>().AddRange(novas);
            try
            {
                await contexto.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                contexto.ChangeTracker.Clear();
            }
        }
    }
}
