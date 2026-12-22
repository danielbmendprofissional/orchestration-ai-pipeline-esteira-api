using System.Linq.Expressions;
using Esteira.Application.Entregas.Queries.Listar;
using Esteira.Application.Entregas.Queries.Painel;
using Esteira.Data.Common.Persistence;
using Esteira.Domain.Analises;
using Esteira.Domain.Entregas;
using Microsoft.EntityFrameworkCore;

namespace Esteira.Data.Entregas
{
    // X2: leitura do painel (EsteiraReadContext, sem tracking), no mesmo escopo por papel da lista (E1c). Número de consultas
    // constante: cada indicador é uma agregação no banco, nunca um laço por Entrega.
    public sealed class PainelDeEntregasQuery(EsteiraReadContext contexto) : IPainelDeEntregasQuery
    {
        private static readonly EtapaDoPainel[] Etapas = Enum.GetValues<EtapaDoPainel>();

        public async Task<DadosDoPainel> LerAsync(
            IReadOnlyList<Guid> aplicacaoIds, IReadOnlyList<DateTime> semanas, string sub, bool ehMor, CancellationToken cancellationToken = default)
        {
            var filtro = new FiltroDeEntregas(GruposDeEntrega.Todas, aplicacaoIds, null);
            var escopo = ListaDeEntregasQuery.Escopo(contexto, filtro, sub, ehMor);
            var abertas = escopo.Where(e => e.Situacao == SituacaoEntrega.Aberta);

            var total = await abertas.CountAsync(cancellationToken);
            var aplicacoes = await abertas.Select(e => e.AplicacaoId).Distinct().CountAsync(cancellationToken);

            var inicio = semanas[0];
            var fim = semanas[^1].AddDays(7);
            var marcos = DefinicoesDoPainel.Marcos(escopo);

            var publicacoes = await PublicacoesAsync(marcos, semanas, inicio, fim, cancellationToken);
            var gate = await GateAsync(marcos, semanas, inicio, fim, cancellationToken);
            var ateProducao = await MediaAsync(marcos, DefinicoesDoPainel.ConclusaoDa(EtapaDoPainel.Prd), DefinicoesDoPainel.HorasAteProducao, inicio, fim, cancellationToken);

            var porEtapa = new Dictionary<EtapaDoPainel, TempoMedioDoPainel>();
            foreach (var etapa in Etapas)
                porEtapa[etapa] = await MediaAsync(marcos, DefinicoesDoPainel.ConclusaoDa(etapa), DefinicoesDoPainel.HorasDa(etapa), inicio, fim, cancellationToken);

            return new DadosDoPainel(total, aplicacoes, publicacoes, gate, ateProducao, porEtapa);
        }

        private static async Task<IReadOnlyList<int>> PublicacoesAsync(
            IQueryable<MarcosDoFluxo> marcos, IReadOnlyList<DateTime> semanas, DateTime inicio, DateTime fim, CancellationToken ct)
        {
            var (s1, s2, s3, s4, s5, s6, s7) = (semanas[1], semanas[2], semanas[3], semanas[4], semanas[5], semanas[6], semanas[7]);
            var linhas = await marcos
                .Where(DefinicoesDoPainel.EhPublicacao)
                .Where(m => m.Prd >= inicio && m.Prd < fim)
                .GroupBy(m => (m.Prd >= s1 ? 1 : 0) + (m.Prd >= s2 ? 1 : 0) + (m.Prd >= s3 ? 1 : 0) + (m.Prd >= s4 ? 1 : 0)
                    + (m.Prd >= s5 ? 1 : 0) + (m.Prd >= s6 ? 1 : 0) + (m.Prd >= s7 ? 1 : 0))
                .Select(g => new { Indice = g.Key, Total = g.Count() })
                .ToListAsync(ct);

            return Enumerable.Range(0, semanas.Count).Select(i => linhas.Where(l => l.Indice == i).Sum(l => l.Total)).ToList();
        }

        private async Task<IReadOnlyList<GateDados>> GateAsync(
            IQueryable<MarcosDoFluxo> marcos, IReadOnlyList<DateTime> semanas, DateTime inicio, DateTime fim, CancellationToken ct)
        {
            var (s1, s2, s3, s4, s5, s6, s7) = (semanas[1], semanas[2], semanas[3], semanas[4], semanas[5], semanas[6], semanas[7]);
            var validos = marcos.Where(DefinicoesDoPainel.Vale).Select(m => m.FluxoId);
            var linhas = await DefinicoesDoPainel.Vigentes(contexto.Set<DecisaoDoGateEntity>())
                .Where(d => validos.Contains(d.FluxoId) && d.DecididaEm >= inicio && d.DecididaEm < fim
                    && (d.Decisao == DecisaoGate.Liberado || d.Decisao == DecisaoGate.Bloqueado))
                .GroupBy(d => new
                {
                    Indice = (d.DecididaEm >= s1 ? 1 : 0) + (d.DecididaEm >= s2 ? 1 : 0) + (d.DecididaEm >= s3 ? 1 : 0) + (d.DecididaEm >= s4 ? 1 : 0)
                        + (d.DecididaEm >= s5 ? 1 : 0) + (d.DecididaEm >= s6 ? 1 : 0) + (d.DecididaEm >= s7 ? 1 : 0),
                    d.Decisao
                })
                .Select(g => new { g.Key.Indice, g.Key.Decisao, Total = g.Count() })
                .ToListAsync(ct);

            return Enumerable.Range(0, semanas.Count)
                .Select(i => new GateDados(
                    linhas.Where(l => l.Indice == i && l.Decisao == DecisaoGate.Liberado).Sum(l => l.Total),
                    linhas.Where(l => l.Indice == i && l.Decisao == DecisaoGate.Bloqueado).Sum(l => l.Total)))
                .ToList();
        }

        // Média e amostra dos Fluxos que valem, com a Etapa concluída dentro da janela e o intervalo definido.
        private static async Task<TempoMedioDoPainel> MediaAsync(
            IQueryable<MarcosDoFluxo> marcos,
            Expression<Func<MarcosDoFluxo, DateTime?>> conclusao,
            Expression<Func<MarcosDoFluxo, double?>> horas,
            DateTime inicio,
            DateTime fim,
            CancellationToken ct)
        {
            var naJanela = Expression.Lambda<Func<MarcosDoFluxo, bool>>(
                Expression.AndAlso(
                    Expression.GreaterThanOrEqual(conclusao.Body, Expression.Constant((DateTime?)inicio, typeof(DateTime?))),
                    Expression.LessThan(conclusao.Body, Expression.Constant((DateTime?)fim, typeof(DateTime?)))),
                conclusao.Parameters);

            var resultado = await marcos
                .Where(DefinicoesDoPainel.Vale)
                .Where(naJanela)
                .Select(horas)
                .Where(h => h != null)
                .GroupBy(_ => 1)
                .Select(g => new { Amostra = g.Count(), Horas = g.Average(h => h) })
                .FirstOrDefaultAsync(ct);

            return resultado is null ? new TempoMedioDoPainel(null, 0) : new TempoMedioDoPainel(resultado.Horas, resultado.Amostra);
        }
    }
}
