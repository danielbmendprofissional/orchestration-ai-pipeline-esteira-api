using Esteira.Application.Aguardando;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas.Aprovacoes;
using Esteira.Data.Common.Persistence;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
using Microsoft.EntityFrameworkCore;

namespace Esteira.Data.Aguardando
{
    // Decisões: QA e HML aguardando aprovação (AprovadorTecnico) e produção aguardando confirmação (Publicador). Um item por Entrega e Etapa.
    // A regra de quem vê é a mesma da leitura da Entrega (`PermissoesDoFluxo`), não uma cópia.
    public sealed class FonteDeEtapasAguardando(EsteiraReadContext contexto) : IFonteDeItens
    {
        public async Task<IReadOnlyList<CandidatoDeItem>> ListarAsync(ContextoDaCaixa caixa, CancellationToken cancellationToken = default)
        {
            var apps = await AplicacoesDaCaixa.IdsAsync(contexto, caixa, cancellationToken);
            if (apps.Count == 0)
                return [];

            var ids = apps.Keys.ToList();
            var entregas = await contexto.Set<EntregaEntity>()
                .Include(e => e.Fluxos).ThenInclude(f => f.Fatias)
                .Include(e => e.Fluxos).ThenInclude(f => f.Etapas)
                .AsSingleQuery() // X8: um retrato só; dividida, uma gravação no meio deixa Fluxo sem Etapas
                .Where(e => ids.Contains(e.AplicacaoId) && e.Situacao == SituacaoEntrega.Aberta
                    && e.Fluxos.Any(f => f.Etapas.Any(x => x.Estado == EstadoEtapa.AguardandoAprovacao)))
                .ToListAsync(cancellationToken);
            if (entregas.Count == 0)
                return [];

            var projetoIds = entregas.SelectMany(e => e.Fluxos).Select(f => f.ProjetoId).Distinct().ToList();
            var entidades = await contexto.Set<ProjetoEntity>().Where(p => projetoIds.Contains(p.Id)).ToListAsync(cancellationToken);
            var projetos = entidades.ToDictionary(p => p.Id, p => p.Nome);
            // ADR-0028: a decisão do front só vira item depois da decisão da API.
            var cadastradas = (await contexto.Set<DependenciaProjetoEntity>().Where(d => projetoIds.Contains(d.ProjetoId))
                    .Select(d => new { d.ProjetoId, d.DependeDeProjetoId }).ToListAsync(cancellationToken))
                .Select(d => (d.ProjetoId, d.DependeDeProjetoId));
            var arestas = entidades.GroupBy(p => p.AplicacaoId)
                .SelectMany(g => OrdemDosProjetos.Arestas(g, cadastradas.Where(a => g.Any(p => p.Id == a.ProjetoId)))).ToList();

            var pedidoIds = entregas.Where(e => e.PedidoDeHotfixId is not null).Select(e => e.PedidoDeHotfixId!.Value).ToList();
            var pedidoPor = await contexto.Set<PedidoDeHotfixEntity>().Where(p => pedidoIds.Contains(p.Id))
                .Select(p => new { p.Id, p.PedidoPorPessoaId }).ToDictionaryAsync(p => p.Id, p => p.PedidoPorPessoaId, cancellationToken);

            var pessoaIds = entregas.Select(e => e.AbertaPorPessoaId).Concat(pedidoPor.Values).Distinct().ToList();
            var subs = await contexto.Set<PessoaEntity>().Where(p => pessoaIds.Contains(p.Id))
                .Select(p => new { p.Id, p.Sub }).ToDictionaryAsync(p => p.Id, p => p.Sub, cancellationToken);

            var candidatos = new List<CandidatoDeItem>();
            foreach (var entrega in entregas)
            {
                var abriu = subs.GetValueOrDefault(entrega.AbertaPorPessoaId);
                var pediu = entrega.PedidoDeHotfixId is { } p && pedidoPor.TryGetValue(p, out var quem) ? subs.GetValueOrDefault(quem) : null;

                foreach (var etapa in new[] { EtapaDoFluxo.Qa, EtapaDoFluxo.Hml, EtapaDoFluxo.Prd })
                {
                    var fluxos = entrega.Fluxos.Where(f => f.Operavel && Aguardando(f.Etapa(etapa))
                        && OrdemDaEntrega.EsperaParaDecidir(f, etapa, entrega.Fluxos, arestas) is null).ToList();
                    if (fluxos.Count == 0)
                        continue;

                    candidatos.Add(Montar(entrega, etapa, fluxos, apps[entrega.AplicacaoId], projetos, abriu, pediu));
                }
            }

            return candidatos;
        }

        // A produção só espera a pessoa enquanto não foi confirmada.
        private static bool Aguardando(EtapaFluxoEntity e)
            => e.Estado == EstadoEtapa.AguardandoAprovacao && (e.Etapa != EtapaDoFluxo.Prd || e.ConfirmadaEm is null);

        private static CandidatoDeItem Montar(
            EntregaEntity entrega, EtapaDoFluxo etapa, List<FluxoEntity> fluxos, Guid aplicacao, Dictionary<long, string> projetos, string? abriu, string? pediu)
        {
            var producao = etapa == EtapaDoFluxo.Prd;
            var nomes = fluxos.Select(f => projetos.GetValueOrDefault(f.ProjetoId, "Projeto")).ToList();
            var fatias = fluxos.SelectMany(f => f.Fatias).Select(f => f.CodigoFatia).Distinct().Order(StringComparer.Ordinal).ToList();
            var sigla = producao ? "produção" : etapa == EtapaDoFluxo.Qa ? "QA" : "HML";

            // Mesma regra da leitura da Entrega: quem abriu (ou pediu o hotfix) não decide a própria Entrega, salvo o MOR (autoaprovação).
            VereditoDoLeitor Regra(AcessoAplicacao acesso, string sub)
            {
                var vistos = fluxos
                    .Select(f => PermissoesDoFluxo.Calcular(f, acesso, leitorAbriu: abriu == sub, e3Ligada: true, leitorPediu: !producao && pediu == sub))
                    .Where(p => producao ? p.PodeConfirmarProducao : p.PodeAprovar)
                    .ToList();
                return new VereditoDoLeitor(vistos.Count > 0, vistos.Count > 0 && vistos.All(p => p.SeraAutoaprovacao));
            }

            return new CandidatoDeItem(
                SecaoDaCaixa.Decisoes, producao ? "confirmar-producao" : "aprovar-etapa", entrega.PublicId.ToString(), EtapaTexto(etapa), aplicacao,
                producao ? "Confirmar produção" : $"Aprovar {sigla}", entrega.Nome ?? "Entrega",
                $"{string.Join(", ", nomes)}{(fatias.Count > 0 ? $" · Fatias {string.Join(", ", fatias)}" : string.Empty)}",
                [.. nomes.Select(n => $"{n}: {sigla} aguardando {(producao ? "confirmação" : "aprovação")}")],
                fluxos.Select(f => f.Etapa(etapa).AtualizadaEm).Min(),
                producao ? PapelAplicacao.Publicador : PapelAplicacao.AprovadorTecnico,
                producao ? OperacaoAplicacao.ConfirmarProducao : OperacaoAplicacao.AprovarEtapa,
                producao ? ["confirmar"] : ["aprovar", "reprovar"], abriu, Regra);
        }

        private static string EtapaTexto(EtapaDoFluxo etapa) => etapa switch
        {
            EtapaDoFluxo.Qa => "qa",
            EtapaDoFluxo.Hml => "hml",
            _ => "prd"
        };
    }
}
