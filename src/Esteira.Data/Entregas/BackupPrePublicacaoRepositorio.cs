using Esteira.Data.Common.Persistence;
using Esteira.Domain.Entregas;
using Microsoft.EntityFrameworkCore;

namespace Esteira.Data.Entregas
{
    // X4: um backup por Fluxo. A unicidade é o índice único em FluxoId; a violação sobe no SaveChanges do UnitOfWork
    // (ViolacaoDeUnicidadeException) e o chamador refaz como substituição.
    public sealed class BackupPrePublicacaoRepositorio(EsteiraContext contexto) : IBackupPrePublicacaoRepositorio
    {
        public Task<BackupPrePublicacaoEntity?> ObterAsync(long fluxoId, CancellationToken cancellationToken = default)
            => contexto.Set<BackupPrePublicacaoEntity>().FirstOrDefaultAsync(b => b.FluxoId == fluxoId, cancellationToken);

        public async Task AdicionarAsync(BackupPrePublicacaoEntity backup, CancellationToken cancellationToken = default)
            => await contexto.Set<BackupPrePublicacaoEntity>().AddAsync(backup, cancellationToken);

        public void DescartarPendentes()
        {
            foreach (var entrada in contexto.ChangeTracker.Entries<BackupPrePublicacaoEntity>().ToList())
                entrada.State = EntityState.Detached;
        }
    }
}
