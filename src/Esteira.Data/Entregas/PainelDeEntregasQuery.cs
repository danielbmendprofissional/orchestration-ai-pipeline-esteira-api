using Esteira.Application.Entregas.Queries.Listar;
using Esteira.Application.Entregas.Queries.Painel;
using Esteira.Data.Common.Persistence;
using Esteira.Domain.Entregas;
using Microsoft.EntityFrameworkCore;

namespace Esteira.Data.Entregas
{
    // X2: leitura do painel (EsteiraReadContext, sem tracking), no mesmo escopo por papel da lista (E1c).
    public sealed class PainelDeEntregasQuery(EsteiraReadContext contexto) : IPainelDeEntregasQuery
    {
        public async Task<DadosDoPainel> LerAsync(IReadOnlyList<Guid> aplicacaoIds, string sub, bool ehMor, CancellationToken cancellationToken = default)
        {
            var filtro = new FiltroDeEntregas(GruposDeEntrega.Todas, aplicacaoIds, null);
            var abertas = ListaDeEntregasQuery.Escopo(contexto, filtro, sub, ehMor).Where(e => e.Situacao == SituacaoEntrega.Aberta);

            var total = await abertas.CountAsync(cancellationToken);
            var aplicacoes = await abertas.Select(e => e.AplicacaoId).Distinct().CountAsync(cancellationToken);
            return new DadosDoPainel(total, aplicacoes);
        }
    }
}
