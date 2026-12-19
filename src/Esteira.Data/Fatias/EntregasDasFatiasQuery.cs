using Esteira.Application.Interfaces.Fatias;
using Esteira.Data.Common.Persistence;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
using Microsoft.EntityFrameworkCore;

namespace Esteira.Data.Fatias
{
    // E1a: Fatia numa Entrega aberta (Situacao Aberta) e num Fluxo não Superado. Fatia repetida em dois Fluxos da mesma Entrega
    // (api + frontend) devolve a mesma Entrega. Entrega encerrada ou Fluxo superado liberam a Fatia (volta a Pronta).
    public sealed class EntregasDasFatiasQuery(EsteiraReadContext contexto) : IEntregasDasFatiasQuery
    {
        public async Task<IReadOnlyDictionary<string, Guid>> ListarAsync(Guid aplicacaoPublicId, CancellationToken cancellationToken = default)
        {
            var linhas = await (
                from ff in contexto.Set<FluxoFatiaEntity>()
                join f in contexto.Set<FluxoEntity>() on ff.FluxoId equals f.Id
                join e in contexto.Set<EntregaEntity>() on f.EntregaId equals e.Id
                join a in contexto.Set<AplicacaoEntity>() on e.AplicacaoId equals a.Id
                where a.PublicId == aplicacaoPublicId && e.Situacao == SituacaoEntrega.Aberta && f.SuperadoEm == null
                orderby e.Id
                select new { ff.CodigoFatia, EntregaId = e.PublicId })
                .ToListAsync(cancellationToken);

            var resultado = new Dictionary<string, Guid>(StringComparer.Ordinal);
            foreach (var l in linhas)
                resultado.TryAdd(l.CodigoFatia.ToUpperInvariant(), l.EntregaId);
            return resultado;
        }
    }
}
