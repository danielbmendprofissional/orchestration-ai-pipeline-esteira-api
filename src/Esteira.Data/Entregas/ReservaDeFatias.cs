using Esteira.Data.Common.Persistence;
using Esteira.Domain.Entregas;
using Microsoft.EntityFrameworkCore;

namespace Esteira.Data.Entregas
{
    // Advisory lock de transação (como o das Ações do bot): sem migração. Solta no commit/rollback da transação do command.
    public sealed class ReservaDeFatias(EsteiraContext contexto) : IReservaDeFatias
    {
        public async Task<IReadOnlyList<string>> TravarEListarEmEntregaAsync(
            long aplicacaoId, IReadOnlyList<string> codigos, CancellationToken cancellationToken = default)
        {
            var chave = $"abrir-entrega:{aplicacaoId}";
            await contexto.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({chave}, 0))", cancellationToken);

            var maiusculos = codigos.Select(c => c.ToUpperInvariant()).ToList();
            return await (
                from ff in contexto.Set<FluxoFatiaEntity>().AsNoTracking()
                join f in contexto.Set<FluxoEntity>().AsNoTracking() on ff.FluxoId equals f.Id
                join e in contexto.Set<EntregaEntity>().AsNoTracking() on f.EntregaId equals e.Id
                where e.AplicacaoId == aplicacaoId && e.Situacao == SituacaoEntrega.Aberta && f.SuperadoEm == null && f.CanceladoEm == null
                      && maiusculos.Contains(ff.CodigoFatia.ToUpper())
                select ff.CodigoFatia.ToUpper())
                .Distinct().ToListAsync(cancellationToken);
        }
    }
}
