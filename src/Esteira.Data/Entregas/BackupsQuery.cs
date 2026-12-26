using Esteira.Application.Entregas.Backups;
using Esteira.Data.Common.Persistence;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
using Microsoft.EntityFrameworkCore;

namespace Esteira.Data.Entregas
{
    // X4.2: backups da Aplicação (EsteiraReadContext, sem tracking). Aplicação, Projeto e versão saem do Fluxo.
    public sealed class BackupsQuery(EsteiraReadContext contexto) : IBackupsQuery
    {
        public Task<long?> ObterAplicacaoAsync(Guid entregaPublicId, CancellationToken cancellationToken = default)
            => contexto.Set<EntregaEntity>().Where(e => e.PublicId == entregaPublicId)
                .Select(e => (long?)e.AplicacaoId).FirstOrDefaultAsync(cancellationToken);

        public async Task<IReadOnlyList<BackupDaEntregaDto>> RecentesAsync(long aplicacaoId, int quantos, CancellationToken cancellationToken = default)
            => await (
                from e in contexto.Set<EntregaEntity>()
                where e.AplicacaoId == aplicacaoId
                from f in e.Fluxos
                join b in contexto.Set<BackupPrePublicacaoEntity>() on f.Id equals b.FluxoId
                join p in contexto.Set<ProjetoEntity>() on f.ProjetoId equals p.Id
                orderby b.FeitoEm descending, b.Id descending
                select new BackupDaEntregaDto(b.Nome, p.Nome, f.Versao, b.FeitoEm))
                .Take(quantos)
                .ToListAsync(cancellationToken);
    }
}
