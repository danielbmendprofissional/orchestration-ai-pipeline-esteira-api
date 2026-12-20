using Esteira.Application.Interfaces.Fatias;
using Esteira.Data.Common.Persistence;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
using Microsoft.EntityFrameworkCore;

namespace Esteira.Data.Fatias
{
    // E1a: Fatia num Fluxo não Superado nem cancelado (E6), em Entrega aberta ou encerrada por conclusão (a Fatia foi entregue: não volta a Pronta).
    // Só a superação (Fluxo com SuperadoEm) libera a Fatia. Fatia repetida em dois Fluxos da mesma Entrega devolve a mesma Entrega.
    public sealed class EntregasDasFatiasQuery(EsteiraReadContext contexto) : IEntregasDasFatiasQuery
    {
        public async Task<IReadOnlyDictionary<string, Guid>> ListarAsync(Guid aplicacaoPublicId, CancellationToken cancellationToken = default)
        {
            var linhas = await (
                from ff in contexto.Set<FluxoFatiaEntity>()
                join f in contexto.Set<FluxoEntity>() on ff.FluxoId equals f.Id
                join e in contexto.Set<EntregaEntity>() on f.EntregaId equals e.Id
                join a in contexto.Set<AplicacaoEntity>() on e.AplicacaoId equals a.Id
                where a.PublicId == aplicacaoPublicId && f.SuperadoEm == null && f.CanceladoEm == null
                // E6 (critério 6): o Fluxo revertido cuja prd não ficou concluida (falhou) nunca chegou à produção: a Fatia volta a Pronta para Entrega.
                && (f.RevertidoEm == null || contexto.Set<EtapaFluxoEntity>().Any(x => x.FluxoId == f.Id && x.Etapa == EtapaDoFluxo.Prd && x.Estado == EstadoEtapa.Concluido))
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
