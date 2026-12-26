using Esteira.Application.Aguardando;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas;
using Esteira.Data.Common.Persistence;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
using Microsoft.EntityFrameworkCore;

namespace Esteira.Data.Aguardando
{
    // Decisão: "Liberar Fatias" (AprovadorNegocio): Entrega publicada em produção cuja Liberação ainda não foi decidida. Só com Features:E4 e E7
    // (sem elas não há Liberação). Um item por Entrega; a regra de autoria é a padrão (quem abriu não libera, salvo o MOR).
    public sealed class FonteDeLiberacaoAguardando(EsteiraReadContext contexto, IOpcoesDaOrquestracao opcoes) : IFonteDeItens
    {
        public async Task<IReadOnlyList<CandidatoDeItem>> ListarAsync(ContextoDaCaixa caixa, CancellationToken cancellationToken = default)
        {
            if (!(opcoes.E4Ligada && opcoes.E7Ligada))
                return [];

            var apps = await AplicacoesDaCaixa.IdsAsync(contexto, caixa, cancellationToken);
            if (apps.Count == 0)
                return [];

            var ids = apps.Keys.ToList();
            var entregas = await contexto.Set<EntregaEntity>()
                .Include(e => e.Fluxos).ThenInclude(f => f.Fatias)
                .Include(e => e.Fluxos).ThenInclude(f => f.Etapas)
                .AsSingleQuery() // X8: um retrato só; dividida, uma gravação no meio deixa Fluxo sem Etapas
                .Where(e => ids.Contains(e.AplicacaoId) && e.Situacao == SituacaoEntrega.Aberta && e.Tipo == TipoEntrega.Normal
                    && e.LiberacaoDecididaEm == null
                    && e.Fluxos.Any(f => f.Etapas.Any(x => x.Etapa == EtapaDoFluxo.Prd && x.Estado == EstadoEtapa.Concluido)))
                .ToListAsync(cancellationToken);

            // O domínio diz se a decisão cabe agora (todos os Fluxos vivos publicados e ainda não decidida).
            entregas = [.. entregas.Where(e => e.PodeDecidirLiberacao().IsSuccess)];
            if (entregas.Count == 0)
                return [];

            var pessoaIds = entregas.Select(e => e.AbertaPorPessoaId).Distinct().ToList();
            var subs = await contexto.Set<PessoaEntity>().Where(p => pessoaIds.Contains(p.Id))
                .Select(p => new { p.Id, p.Sub }).ToDictionaryAsync(p => p.Id, p => p.Sub, cancellationToken);

            return [.. entregas.Select(e =>
            {
                var fatias = e.Fluxos.Where(f => f.Vivo).SelectMany(f => f.Fatias).Select(f => f.CodigoFatia).Distinct().Order(StringComparer.Ordinal).ToList();
                var desde = e.Fluxos.SelectMany(f => f.Etapas).Where(x => x.Etapa == EtapaDoFluxo.Prd).Select(x => x.AtualizadaEm).DefaultIfEmpty(e.AbertaEm).Max();
                return new CandidatoDeItem(
                    SecaoDaCaixa.Decisoes, "liberar-fatias", e.PublicId.ToString(), null, apps[e.AplicacaoId], "Liberar Fatias", e.Nome ?? "Entrega",
                    fatias.Count > 0 ? $"Fatias {string.Join(", ", fatias)}" : "Entrega publicada em produção", [.. fatias.Select(f => $"Fatia {f} aguardando liberação")],
                    desde, PapelAplicacao.AprovadorNegocio, OperacaoAplicacao.LiberarFatia, ["liberar"], subs.GetValueOrDefault(e.AbertaPorPessoaId));
            })];
        }
    }
}
