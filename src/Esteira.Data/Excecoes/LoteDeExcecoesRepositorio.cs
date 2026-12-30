using Esteira.Application.Excecoes;
using Esteira.Data.Common.Persistence;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
using Microsoft.EntityFrameworkCore;

namespace Esteira.Data.Excecoes
{
    public sealed class LoteDeExcecoesRepositorio(EsteiraContext contexto) : ILoteDeExcecoesRepositorio
    {
        public async Task<EtapaDoLote?> LocalizarEtapaAsync(Guid entregaPublicId, Guid fluxoPublicId, EtapaDoFluxo etapa, CancellationToken cancellationToken = default)
        {
            var achada = await (
                from e in contexto.Set<EtapaFluxoEntity>().AsNoTracking()
                join f in contexto.Set<FluxoEntity>().AsNoTracking() on e.FluxoId equals f.Id
                join en in contexto.Set<EntregaEntity>().AsNoTracking() on f.EntregaId equals en.Id
                where en.PublicId == entregaPublicId && f.PublicId == fluxoPublicId && e.Etapa == etapa
                select new { en.AplicacaoId, FluxoId = f.Id, e.Estado, EntregaId = en.Id })
                .FirstOrDefaultAsync(cancellationToken);
            return achada is null ? null : new EtapaDoLote(achada.AplicacaoId, achada.FluxoId, achada.Estado, achada.EntregaId);
        }

        // Advisory lock de transação (liberado no commit/rollback) por Aplicação+Ambiente. Escolhido no lugar de SERIALIZABLE (exigiria retry
        // em todo o handler) e de índice único (várias `ativas` do mesmo tipo são legítimas: renovação): o segundo lote espera o primeiro
        // comitar e só então relê as vigentes (READ COMMITTED vê o commit). hashtextextended: hash estável de 64 bits no Postgres.
        public async Task TravarAsync(long aplicacaoId, AmbienteDeploy ambiente, CancellationToken cancellationToken = default)
        {
            var chave = $"excecao-lote:{aplicacaoId}:{(int)ambiente}";
            await contexto.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({chave}, 0))", cancellationToken);
        }
    }
}
