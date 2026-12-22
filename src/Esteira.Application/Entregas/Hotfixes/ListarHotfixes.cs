using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas.Queries.Obter;
using Esteira.Application.Fatias;
using Esteira.Application.Fatias.Consultas;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;
using MediatR;

namespace Esteira.Application.Entregas.Hotfixes
{
    // Pedido gravado, com o Projeto e a Entrega que o ocupa (não cancelada e não superada; nula = aceita abertura).
    public sealed record PedidoDaLista(
        Guid AplicacaoId, long IssueNumero, string Motivo, ExecutorDoHotfix Executor, string PedidoPorSub, string PedidoPorNome, DateTime PedidoEm,
        Guid ProjetoPublicId, string ProjetoNome, string ProjetoCaminho, long ProjetoGitLabId, Stack Stack,
        Guid? EntregaId = null, bool EntregaConcluida = false, TipoAcaoBot? DecisaoEmAndamento = null);

    public interface IPedidosDeHotfixQuery
    {
        Task<IReadOnlyList<PedidoDaLista>> ListarAsync(IReadOnlyCollection<Guid> aplicacaoIds, CancellationToken cancellationToken = default);
    }

    // `Autoaprovacao`: o MOR que pediu aprova, mas com motivo obrigatório.
    public sealed record PermissoesDoHotfixDto(
        bool PodeAprovar, bool PodeReprovar, bool PodeReabrir, bool PodeAbrirEntrega, bool Autoaprovacao);

    // `StatusPipeline`: o CI da MR (success, failed, running, pending...); nulo sem pipeline.
    public sealed record MrDaListaDeHotfixDto(
        string? Repositorio, long Iid, string Titulo, string Estado, string Branch,
        string? Link, string? StatusPipeline);

    // Issue `Hotfix:` criada à mão: Projeto, executor, quem pediu e quando vêm nulos e não há ações. Os nulos saem como `null` (ContratoComNulosResolver).
    public sealed record HotfixNaListaDto(
        IdNomeDto Aplicacao, long Issue, string Motivo, string? LinkIssue,
        IdNomeDto? Projeto, string? Executor, NomeDto? PedidoPor,
        DateTime? PedidoEm, string Estado, MrDaListaDeHotfixDto? Mr,
        Guid? EntregaId, PermissoesDoHotfixDto Permissoes, string? DecisaoEmAndamento = null);

    public sealed record AvisoDaListaDeHotfixDto(IdNomeDto Aplicacao, string Codigo, string Mensagem);

    public sealed record ListaDeHotfixesDto(IReadOnlyList<HotfixNaListaDto> Itens, IReadOnlyList<AvisoDaListaDeHotfixDto> Avisos);

    // E3b.4: o job de e-mail roda sem sessão; `Leitor` diz de quem é a leitura (nulo = o usuário da requisição, como na E3c).
    public sealed record LeitorDaListaDeHotfix(string Sub, bool EhMor);

    public sealed record ListarHotfixesQuery(Guid? AplicacaoId = null, LeitorDaListaDeHotfix? Leitor = null) : IRequest<Result<ListaDeHotfixesDto>>;

    public sealed class ListarHotfixesHandler(
        IPainelAplicacaoQuery aplicacoes, IPedidosDeHotfixQuery pedidos, IAcessoAplicacaoQuery acesso, IAutorizacaoAplicacao autorizacao,
        IGitLab gitlab, IUsuarioAtual usuario, LinksDoGitLab links)
        : IRequestHandler<ListarHotfixesQuery, Result<ListaDeHotfixesDto>>
    {
        private static readonly PermissoesDoHotfixDto SemAcoes = new(false, false, false, false, false);

        private static readonly Erro Indisponivel = new("gitlab.indisponivel", "Não foi possível ler o GitLab agora. Tente novamente.", TipoErro.Failure);

        // O que se lê do GitLab de uma Aplicação: ou os itens, ou o motivo de ela ter ficado de fora (nunca derruba as outras).
        private sealed record Lida(IReadOnlyList<HotfixNaListaDto> Itens, AvisoDaListaDeHotfixDto? Aviso);

        public async Task<Result<ListaDeHotfixesDto>> Handle(ListarHotfixesQuery request, CancellationToken cancellationToken)
        {
            var (sub, ehMor) = request.Leitor is { } leitor ? (leitor.Sub, leitor.EhMor) : (usuario.Id, usuario.EhMor);
            var visiveis = await aplicacoes.ListarVisiveisAsync(sub, ehMor, cancellationToken);
            if (request.AplicacaoId is { } pedida)
            {
                visiveis = visiveis.Where(a => a.Id == pedida).ToList();
                if (visiveis.Count == 0)
                    return Result<ListaDeHotfixesDto>.Falha(AutorizacaoAplicacao.NaoEncontrada);
            }

            var gravados = (await pedidos.ListarAsync(visiveis.Select(a => a.Id).ToList(), cancellationToken)).ToLookup(p => p.AplicacaoId);

            // Banco em sequência (o DbContext não aceita consultas simultâneas); só o GitLab corre em paralelo.
            var comAcesso = new List<(AplicacaoNoPainel App, AcessoAplicacao Acesso)>();
            foreach (var app in visiveis)
            {
                if (await acesso.ResolverIdAsync(app.Id, cancellationToken) is { } id)
                    comAcesso.Add((app, request.Leitor is null
                        ? await autorizacao.ObterAcessoAsync(id, cancellationToken)
                        : new AcessoAplicacao(ehMor, await acesso.PapeisAsync(id, sub, cancellationToken))));
            }

            var lidas = await Task.WhenAll(comAcesso.Select(x => LerAsync(x.App, x.Acesso, [.. gravados[x.App.Id]], sub, ehMor, cancellationToken)));

            return Result<ListaDeHotfixesDto>.Sucesso(new ListaDeHotfixesDto(
                lidas.SelectMany(l => l.Itens).ToList(),
                lidas.Where(l => l.Aviso is not null).Select(l => l.Aviso!).ToList()));
        }

        private async Task<Lida> LerAsync(AplicacaoNoPainel app, AcessoAplicacao papel, IReadOnlyList<PedidoDaLista> dela, string sub, bool ehMor, CancellationToken ct)
        {
            Lida Fora(Erro erro) => new([], new AvisoDaListaDeHotfixDto(new IdNomeDto(app.Id, app.Nome), erro.Code, erro.Message));

            if (app.WorkspaceId is not { } workspace)
                return Fora(PainelErros.SemWorkspace);

            try
            {
                // Issue criada à mão: os repositórios que o Painel lê. Pedido: o repositório do Projeto dele.
                var entrada = app.Entrada.Projetos;
                var projetos = entrada.Values.Concat(dela.Select(p => p.ProjetoGitLabId)).Distinct().ToList();
                var issuesTarefa = gitlab.ListarIssuesAsync(app.GrupoCaminho, workspace, ct);
                var mrsTarefas = projetos.Select(p => gitlab.ListarMergeRequestsAsync(app.GrupoCaminho, p, ct)).ToList();
                await Task.WhenAll(new Task[] { issuesTarefa }.Concat(mrsTarefas));

                var issues = await issuesTarefa;
                if (!issues.IsSuccess)
                    return Fora(issues.Errors[0]);

                var mrs = new Dictionary<long, IReadOnlyList<MergeRequestGitLabDto>>();
                for (var i = 0; i < projetos.Count; i++)
                {
                    var r = await mrsTarefas[i];
                    if (!r.IsSuccess)
                        return Fora(r.Errors[0]);
                    mrs[projetos[i]] = r.Value;
                }

                var porIssue = dela.ToDictionary(p => p.IssueNumero);
                var fechadas = issues.Value.Where(i => string.Equals(i.Estado, "closed", StringComparison.OrdinalIgnoreCase)).Select(i => i.Iid).ToHashSet();

                var aMao = DerivadorDeHotfix
                    .Derivar(issues.Value.Where(i => !porIssue.ContainsKey(i.Iid)), entrada.SelectMany(p => mrs[p.Value].Select(m => (p.Key, m))))
                    .Select(h => (Lido: h, Pedido: (PedidoDaLista?)null));
                var pedidosLidos = dela.SelectMany(p => DerivadorDeHotfix
                    .Derivar(issues.Value.Where(i => i.Iid == p.IssueNumero), mrs[p.ProjetoGitLabId].Select(m => (Repositorio(p.Stack), m)))
                    .Select(h => (Lido: h, Pedido: (PedidoDaLista?)p)));

                var visiveis = aMao.Concat(pedidosLidos)
                    .Where(x => !(fechadas.Contains(x.Lido.Iid) && x.Lido.Estado != EstadoDoHotfix.ProntoParaEntrega))
                    .Where(x => x.Pedido?.EntregaConcluida != true)
                    .OrderByDescending(x => x.Lido.Iid)
                    .ToList();

                var comCi = await Task.WhenAll(visiveis.Select(x => LerCiAsync(app, x.Lido, x.Pedido, ct)));
                var itens = comCi.Zip(visiveis, (c, x) => Montar(app, papel, c.Lido, x.Pedido, sub, ehMor)).ToList();
                var falha = comCi.Select(c => c.Erro).FirstOrDefault(e => e is not null);

                return new Lida(itens, falha is null ? null : new AvisoDaListaDeHotfixDto(new IdNomeDto(app.Id, app.Nome), falha.Code, falha.Message));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return Fora(Indisponivel);
            }
        }

        // A listagem de MRs do GitLab não devolve o pipeline: o CI do pedido com MR aberta vem da leitura da MR. Falha não tira o item.
        private async Task<(HotfixLido Lido, Erro? Erro)> LerCiAsync(AplicacaoNoPainel app, HotfixLido h, PedidoDaLista? pedido, CancellationToken ct)
        {
            if (pedido is null || h is not { Estado: EstadoDoHotfix.MrAberta, Mr: { StatusPipeline: null } mr })
                return (h, null);

            try
            {
                var lida = await gitlab.ObterMergeRequestAsync(app.GrupoCaminho, pedido.ProjetoGitLabId, mr.Iid, ct);
                return lida.IsSuccess ? (h with { Mr = mr with { StatusPipeline = lida.Value.StatusPipeline } }, null) : (h, lida.Errors[0]);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return (h, Indisponivel);
            }
        }

        private static RepositorioFatia Repositorio(Stack stack) => stack == Stack.Angular ? RepositorioFatia.Frontend : RepositorioFatia.Api;

        private HotfixNaListaDto Montar(AplicacaoNoPainel app, AcessoAplicacao papel, HotfixLido h, PedidoDaLista? pedido, string sub, bool ehMor)
        {
            var mr = h.Mr ?? h.MrFechada;
            var mrDto = mr is null
                ? null
                : new MrDaListaDeHotfixDto(
                    pedido?.Stack is Stack.Outro ? null : PainelErros.Texto(mr.Repositorio), mr.Iid, PainelErros.Cortar(mr.Titulo), mr.Estado,
                    PainelErros.Cortar(mr.Branch), links.Mr(pedido?.ProjetoCaminho ?? app.CaminhoDe(mr.Repositorio), mr.Iid), mr.StatusPipeline);

            return new HotfixNaListaDto(
                new IdNomeDto(app.Id, app.Nome),
                h.Iid,
                pedido?.Motivo ?? PainelErros.Cortar(h.Motivo),
                links.Issue(app.WorkspaceCaminho, h.Iid),
                pedido is null ? null : new IdNomeDto(pedido.ProjetoPublicId, pedido.ProjetoNome),
                pedido is null ? null : pedido.Executor == ExecutorDoHotfix.Agente ? "agente" : "humano",
                pedido is null ? null : new NomeDto(pedido.PedidoPorNome),
                pedido?.PedidoEm,
                h.Estado switch
                {
                    EstadoDoHotfix.MrAberta => "mr-aberta",
                    EstadoDoHotfix.ProntoParaEntrega => "pronto-para-entrega",
                    _ => "aguardando-a-correcao",
                },
                mrDto,
                pedido?.EntregaId,
                pedido is null ? SemAcoes : Permissoes(papel, h, pedido, sub, ehMor),
                pedido?.DecisaoEmAndamento switch
                {
                    TipoAcaoBot.Aprovar => "aprovar",
                    TipoAcaoBot.Reprovar => "reprovar",
                    TipoAcaoBot.Reabrir => "reabrir",
                    _ => null,
                });
        }

        // Decidir a MR: Aprovador técnico ou MOR, sem outra decisão em andamento. Quem pediu não aprova (o MOR aprova, como autoaprovação).
        private static PermissoesDoHotfixDto Permissoes(AcessoAplicacao papel, HotfixLido h, PedidoDaLista pedido, string sub, bool ehMor)
        {
            var decide = papel.Pode(OperacaoAplicacao.DecidirFatia) && pedido.DecisaoEmAndamento is null;
            var aberta = h.Estado == EstadoDoHotfix.MrAberta;
            var pediu = pedido.PedidoPorSub == sub;
            var aprova = decide && aberta && (!pediu || ehMor)
                && string.Equals(h.Mr?.StatusPipeline, "success", StringComparison.OrdinalIgnoreCase);

            return new PermissoesDoHotfixDto(
                PodeAprovar: aprova,
                PodeReprovar: decide && aberta,
                PodeReabrir: decide && h.MrFechada is not null,
                PodeAbrirEntrega: papel.Pode(OperacaoAplicacao.AbrirEntrega) && h.Estado == EstadoDoHotfix.ProntoParaEntrega && pedido.EntregaId is null,
                Autoaprovacao: aprova && pediu);
        }
    }
}
