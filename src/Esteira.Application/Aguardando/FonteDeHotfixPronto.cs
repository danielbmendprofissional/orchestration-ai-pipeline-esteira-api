using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas.Hotfixes;
using Esteira.Application.Entregas.Queries.Obter;
using Esteira.Application.Fatias;
using Esteira.Application.Interfaces.Cache;
using Esteira.Domain.Aplicacoes;
using MediatR;

namespace Esteira.Application.Aguardando
{
    // Hotfix na caixa, pela mesma leitura da E3c (`ListarHotfixesQuery`): Decisão "Hotfix pronto para abrir a Entrega" (quem pode `AbrirEntrega`)
    // e, para quem pediu, o pedido que espera a aprovação da MR (Para acompanhar). A leitura do GitLab fica em cache curto por Aplicação,
    // para não chamar o GitLab a cada pessoa; o que é do banco (Entrega já aberta, quem pediu) é sempre lido na hora.
    // Falha do GitLab (exceção ou aviso da lista): sem item e sem erro; leitura com aviso não vai para o cache.
    public sealed class FonteDeHotfixPronto(ISender mediator, IPedidosDeHotfixQuery pedidos, ICacheService cache, TimeProvider relogio) : IFonteDeItens
    {
        public static readonly TimeSpan DuracaoDoCache = TimeSpan.FromSeconds(60);

        public async Task<IReadOnlyList<CandidatoDeItem>> ListarAsync(ContextoDaCaixa contexto, CancellationToken cancellationToken = default)
        {
            if (contexto.Aplicacoes.Count == 0)
                return [];

            var gravados = (await pedidos.ListarAsync([.. contexto.Aplicacoes.Select(a => a.Id)], cancellationToken))
                .ToLookup(p => (p.AplicacaoId, p.IssueNumero));
            var agora = relogio.GetUtcNow().UtcDateTime;
            var candidatos = new List<CandidatoDeItem>();

            // Banco em sequência: o handler da lista usa o DbContext do escopo.
            foreach (var app in contexto.Aplicacoes)
            {
                var lista = await LerAsync(app.Id, new LeitorDaListaDeHotfix(contexto.Sub, contexto.EhMor), cancellationToken);
                foreach (var h in lista.Where(h => h.EntregaId is null))
                {
                    var pedido = gravados[(app.Id, h.Issue)].FirstOrDefault();
                    if (pedido?.EntregaId is not null)
                        continue;

                    if (h.Estado == "pronto-para-entrega")
                        candidatos.Add(Pronto(app, h, pedido, agora));
                    else if (h.Estado == "mr-aberta" && pedido is not null && pedido.PedidoPorSub == contexto.Sub)
                        candidatos.Add(Aguardando(app, h, pedido));
                }
            }

            return candidatos;
        }

        // A leitura leva a pessoa da caixa (`Leitor`): o job de e-mail roda sem usuário na requisição. O cache é por Aplicação e a lista
        // não depende de quem lê (as permissões do hotfix não são usadas aqui), então a regra da E3c fica uma só.
        private async Task<IReadOnlyList<HotfixNaListaDto>> LerAsync(Guid aplicacaoId, LeitorDaListaDeHotfix leitor, CancellationToken ct)
        {
            try
            {
                var lista = await cache.ObterOuCriarAsync(
                    $"aguardando:hotfixes:{aplicacaoId}",
                    async () =>
                    {
                        var r = await mediator.Send(new ListarHotfixesQuery(aplicacaoId, leitor), ct);
                        return r.IsSuccess ? r.Value : new ListaDeHotfixesDto([], [new AvisoDaListaDeHotfixDto(new IdNomeDto(aplicacaoId, string.Empty), "hotfix.indisponivel", "indisponível")]);
                    },
                    DuracaoDoCache,
                    l => l.Avisos.Count == 0);

                return lista.Avisos.Count == 0 ? lista.Itens : [];
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return [];
            }
        }

        private static CandidatoDeItem Pronto(AplicacaoNoPainel app, HotfixNaListaDto h, PedidoDaLista? pedido, DateTime agora)
            => new(
                SecaoDaCaixa.Decisoes, "hotfix-pronto", $"{app.Id}:{h.Issue}", null, app.Id, "Hotfix pronto para abrir a Entrega", $"#{h.Issue}", h.Motivo,
                Evidencias(h), pedido?.PedidoEm ?? h.PedidoEm ?? agora, PapelAplicacao.Membro, OperacaoAplicacao.AbrirEntrega, ["abrir-entrega"], pedido?.PedidoPorSub);

        private static CandidatoDeItem Aguardando(AplicacaoNoPainel app, HotfixNaListaDto h, PedidoDaLista pedido)
            => new(
                SecaoDaCaixa.ParaAcompanhar, "pedido-hotfix", $"{app.Id}:{h.Issue}", null, app.Id, "Seu pedido de hotfix espera a aprovação da MR", $"#{h.Issue}", h.Motivo,
                Evidencias(h), pedido.PedidoEm, PapelAplicacao.AprovadorTecnico, OperacaoAplicacao.Ver, [], pedido.PedidoPorSub,
                (_, sub) => new VereditoDoLeitor(sub == pedido.PedidoPorSub, false));

        private static IReadOnlyList<string> Evidencias(HotfixNaListaDto h)
            => h.Mr is null ? [] : [$"MR !{h.Mr.Iid}{(h.Mr.StatusPipeline is null ? string.Empty : $" · pipeline {h.Mr.StatusPipeline}")}"];
    }
}
