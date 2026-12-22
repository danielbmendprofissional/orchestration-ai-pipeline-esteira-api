using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Common.Paginacao;
using Esteira.Application.Entregas.Hotfixes;
using Esteira.Application.Entregas.Queries.Listar;
using Esteira.Application.Entregas.Queries.Obter;
using Esteira.Application.Fatias;
using Esteira.Application.Fatias.Consultas;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas
{
    // E3c.3 (spec 16, critérios 3, 8, 9): GET /hotfixes (handler) e o `tipo` nas leituras de Entrega.
    [Trait("Fatia", "E3c")]
    public class ListarHotfixesHandlerE3cTests
    {
        private static readonly DateTime T0 = new(2026, 12, 21, 9, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private readonly IPainelAplicacaoQuery _apps = Substitute.For<IPainelAplicacaoQuery>();
        private readonly IPedidosDeHotfixQuery _pedidos = Substitute.For<IPedidosDeHotfixQuery>();
        private readonly IAcessoAplicacaoQuery _acesso = Substitute.For<IAcessoAplicacaoQuery>();
        private readonly IAutorizacaoAplicacao _autorizacao = Substitute.For<IAutorizacaoAplicacao>();
        private readonly IGitLab _gitlab = Substitute.For<IGitLab>();
        private readonly IUsuarioAtual _usuario = Substitute.For<IUsuarioAtual>();

        private static readonly AplicacaoNoPainel Demo = new(
            Guid.NewGuid(), "Demo", "DEM", "demo", 10, "demo/demo-workspace",
            [new ProjetoNoPainel(RepositorioFatia.Api, 1, "demo/demo-api", 100), new ProjetoNoPainel(RepositorioFatia.Frontend, 2, "demo/demo-front", 200)]);

        private static readonly AplicacaoNoPainel Outra = new(
            Guid.NewGuid(), "Outra", "OUT", "outra", 20, "outra/outra-workspace", [new ProjetoNoPainel(RepositorioFatia.Api, 3, "outra/outra-api", 300)]);

        private static readonly Guid ProjetoApi = Guid.NewGuid();
        private readonly List<PedidoDaLista> _gravados = [];

        public ListarHotfixesHandlerE3cTests()
        {
            _usuario.Id.Returns("sub-eu");
            _apps.ListarVisiveisAsync("sub-eu", Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns([Demo]);
            _acesso.ResolverIdAsync(Demo.Id, Arg.Any<CancellationToken>()).Returns(7L);
            _acesso.ResolverIdAsync(Outra.Id, Arg.Any<CancellationToken>()).Returns(8L);
            Papel(PapelAplicacao.AprovadorTecnico);
            _pedidos.ListarAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>()).Returns(_gravados);
            Issues("demo", 10);
            Mrs("demo", 1);
            Mrs("demo", 2);
        }

        private void Papel(params PapelAplicacao[] papeis)
        {
            var acesso = new AcessoAplicacao(_usuario.EhMor, papeis);
            _autorizacao.ObterAcessoAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(acesso);
        }

        private void Mor()
        {
            _usuario.EhMor.Returns(true);
            Papel();
        }

        private void Issues(string grupo, long workspace, params IssueGitLabDto[] issues)
            => _gitlab.ListarIssuesAsync(grupo, workspace, Arg.Any<CancellationToken>())
                .Returns(Result<IReadOnlyList<IssueGitLabDto>>.Sucesso(issues));

        private void Mrs(string grupo, long projeto, params MergeRequestGitLabDto[] mrs)
            => _gitlab.ListarMergeRequestsAsync(grupo, projeto, Arg.Any<CancellationToken>())
                .Returns(Result<IReadOnlyList<MergeRequestGitLabDto>>.Sucesso(mrs));

        private static IssueGitLabDto Issue(long iid, string estado = "opened", string motivo = "titulo da issue")
            => new(iid, $"Hotfix: {motivo}", estado, ["ready-for-human"]);

        private static MergeRequestGitLabDto Mr(long iid, long issue, string estado = "opened", string? ci = "success")
            => new(iid, "Corrige", estado, "hotfix/x", $"Fecha #{issue}", ci);

        private void Pedido(long issue, string porSub = "sub-outro", Guid? entrega = null, bool concluida = false, Guid? aplicacao = null)
            => _gravados.Add(new PedidoDaLista(
                aplicacao ?? Demo.Id, issue, "Login @todos quebrado", ExecutorDoHotfix.Agente, porSub, "Ana", T0,
                ProjetoApi, "api", "demo/demo-api", 1, Stack.Dotnet, entrega, concluida));

        private async Task<ListaDeHotfixesDto> ListarAsync(Guid? aplicacao = null)
        {
            var r = await Handler().Handle(new ListarHotfixesQuery(aplicacao), Ct);
            r.IsSuccess.Should().BeTrue();
            return r.Value;
        }

        private ListarHotfixesHandler Handler()
            => new(_apps, _pedidos, _acesso, _autorizacao, _gitlab, _usuario, new LinksDoGitLab("https://gitlab.exemplo.com"));

        [Fact, DisplayName("8: item do pedido traz o motivo do banco, Projeto, executor, quem pediu, estado, MR com CI e permissoes")]
        public async Task Item()
        {
            Pedido(51);
            Issues("demo", 10, Issue(51, motivo: "Login ＠todos quebrado"));
            Mrs("demo", 1, Mr(9, 51));

            var item = (await ListarAsync()).Itens.Should().ContainSingle().Subject;

            item.Aplicacao.Should().Be(new IdNomeDto(Demo.Id, "Demo"));
            (item.Issue, item.Motivo, item.Estado, item.Executor, item.PedidoPor, item.PedidoEm, item.EntregaId)
                .Should().Be((51, "Login @todos quebrado", "mr-aberta", "agente", new NomeDto("Ana"), T0, null));
            item.Projeto.Should().Be(new IdNomeDto(ProjetoApi, "api"));
            item.LinkIssue.Should().Be("https://gitlab.exemplo.com/demo/demo-workspace/-/issues/51");
            item.Mr.Should().Be(new MrDaListaDeHotfixDto(
                "api", 9, "Corrige", "opened", "hotfix/x", "https://gitlab.exemplo.com/demo/demo-api/-/merge_requests/9", "success"));
            item.Permissoes.Should().Be(new PermissoesDoHotfixDto(true, true, false, false, false));
        }

        [Fact, DisplayName("8: o estado do pedido sai só das MRs do repositório do Projeto dele")]
        public async Task SoORepositorioDoProjeto()
        {
            Pedido(51);
            Issues("demo", 10, Issue(51));
            Mrs("demo", 2, Mr(4, 51, "merged"));

            var item = (await ListarAsync()).Itens.Single();

            (item.Estado, item.Mr, item.Permissoes.PodeAbrirEntrega).Should().Be(("aguardando-a-correcao", null, false));
        }

        [Fact, DisplayName("8: MOR vê as Aplicações que a consulta devolve para ele, e o filtro aplicacaoId restringe")]
        public async Task Escopo()
        {
            Mor();
            _apps.ListarVisiveisAsync("sub-eu", true, Arg.Any<CancellationToken>()).Returns([Demo, Outra]);
            Issues("demo", 10, Issue(51));
            Issues("outra", 20, Issue(61));
            Mrs("outra", 3);

            (await ListarAsync()).Itens.Select(i => i.Issue).Should().BeEquivalentTo([51L, 61L]);
            (await ListarAsync(Outra.Id)).Itens.Select(i => i.Issue).Should().Equal(61L);
        }

        [Fact, DisplayName("3: aplicacaoId sem papel responde 404 sem ler o GitLab")]
        public async Task SemPapel()
        {
            var r = await Handler().Handle(new ListarHotfixesQuery(Outra.Id), Ct);

            r.IsSuccess.Should().BeFalse();
            r.Errors[0].Should().Be(AutorizacaoAplicacao.NaoEncontrada);
            await _gitlab.DidNotReceiveWithAnyArgs().ListarIssuesAsync(default!, default, default);
        }

        [Fact, DisplayName("8: issue fechada sem MR mergeada sai; fechada com MR mergeada fica Pronta")]
        public async Task Fechadas()
        {
            Pedido(51);
            Pedido(52);
            Issues("demo", 10, Issue(51, "closed"), Issue(52, "closed"), Issue(53, "closed"));
            Mrs("demo", 1, Mr(9, 52, "merged"));

            var itens = (await ListarAsync()).Itens;

            itens.Select(i => (i.Issue, i.Estado)).Should().Equal((52L, "pronto-para-entrega"));
        }

        [Fact, DisplayName("8: pedido de Entrega concluída sai; com Entrega aberta fica, com entregaId e sem abrir de novo")]
        public async Task ComEntrega()
        {
            var entrega = Guid.NewGuid();
            Pedido(51, entrega: Guid.NewGuid(), concluida: true);
            Pedido(52, entrega: entrega);
            Issues("demo", 10, Issue(51), Issue(52));
            Mrs("demo", 1, Mr(8, 51, "merged"), Mr(9, 52, "merged"));

            var item = (await ListarAsync()).Itens.Should().ContainSingle().Subject;

            (item.Issue, item.EntregaId, item.Permissoes.PodeAbrirEntrega).Should().Be((52L, entrega, false));
        }

        [Fact, DisplayName("8: issue Hotfix criada à mão aparece sem quem pediu, sem Projeto e sem ações")]
        public async Task CriadaAMao()
        {
            Mor();
            Issues("demo", 10, Issue(51, motivo: "Feita à mão"));
            Mrs("demo", 2, Mr(9, 51));

            var item = (await ListarAsync()).Itens.Should().ContainSingle().Subject;

            (item.Motivo, item.Estado, item.Projeto, item.Executor, item.PedidoPor, item.PedidoEm, item.Mr!.Repositorio)
                .Should().Be(("Feita à mão", "mr-aberta", null, null, null, null, "frontend"));
            item.Permissoes.Should().Be(new PermissoesDoHotfixDto(false, false, false, false, false));
        }

        [Theory, DisplayName("8: permissões por papel com MR aberta")]
        [InlineData(PapelAplicacao.AprovadorTecnico, true)]
        [InlineData(PapelAplicacao.Membro, false)]
        [InlineData(PapelAplicacao.Publicador, false)]
        public async Task PorPapel(PapelAplicacao papel, bool decide)
        {
            Papel(papel);
            Pedido(51);
            Issues("demo", 10, Issue(51));
            Mrs("demo", 1, Mr(9, 51));

            var p = (await ListarAsync()).Itens.Single().Permissoes;

            (p.PodeAprovar, p.PodeReprovar).Should().Be((decide, decide));
        }

        [Theory, DisplayName("8: sem CI verde não aprova, mas reprova")]
        [InlineData("failed")]
        [InlineData("running")]
        [InlineData(null)]
        public async Task CiNaoVerde(string? ci)
        {
            Pedido(51);
            Issues("demo", 10, Issue(51));
            Mrs("demo", 1, Mr(9, 51, ci: ci));

            var item = (await ListarAsync()).Itens.Single();

            (item.Mr!.StatusPipeline, item.Permissoes.PodeAprovar, item.Permissoes.PodeReprovar).Should().Be((ci, false, true));
        }

        [Fact, DisplayName("8: quem pediu não aprova; o MOR que pediu aprova como autoaprovação")]
        public async Task QuemPediu()
        {
            Pedido(51, porSub: "sub-eu");
            Issues("demo", 10, Issue(51));
            Mrs("demo", 1, Mr(9, 51));

            var comum = (await ListarAsync()).Itens.Single().Permissoes;
            (comum.PodeAprovar, comum.PodeReprovar, comum.Autoaprovacao).Should().Be((false, true, false));

            Mor();
            var mor = (await ListarAsync()).Itens.Single().Permissoes;
            (mor.PodeAprovar, mor.Autoaprovacao).Should().Be((true, true));
        }

        [Fact, DisplayName("8: MR fechada sem merge volta a Aguardando a correção, com a MR fechada e podeReabrir")]
        public async Task MrFechada()
        {
            Pedido(51);
            Issues("demo", 10, Issue(51));
            Mrs("demo", 1, Mr(7, 51, "closed"), Mr(9, 51, "closed"));

            var item = (await ListarAsync()).Itens.Single();

            (item.Estado, item.Mr!.Iid, item.Mr.Estado).Should().Be(("aguardando-a-correcao", 9L, "closed"));
            item.Permissoes.Should().Be(new PermissoesDoHotfixDto(false, false, true, false, false));
        }

        [Theory, DisplayName("8: Pronto para Entrega: abre o Membro (ou MOR), não o Publicador")]
        [InlineData(PapelAplicacao.Membro, true)]
        [InlineData(PapelAplicacao.Publicador, false)]
        public async Task AbrirEntrega(PapelAplicacao papel, bool pode)
        {
            Papel(papel);
            Pedido(51);
            Issues("demo", 10, Issue(51));
            Mrs("demo", 1, Mr(9, 51, "merged"));

            var item = (await ListarAsync()).Itens.Single();

            (item.Estado, item.Permissoes.PodeAbrirEntrega).Should().Be(("pronto-para-entrega", pode));
        }

        [Theory, DisplayName("9: GitLab falha (ou lança) em uma Aplicação: as demais voltam, com um aviso")]
        [InlineData(false)]
        [InlineData(true)]
        public async Task FalhaParcial(bool lanca)
        {
            _apps.ListarVisiveisAsync("sub-eu", false, Arg.Any<CancellationToken>()).Returns([Demo, Outra]);
            Issues("demo", 10, Issue(51));
            if (lanca)
                _gitlab.ListarIssuesAsync("outra", 20, Arg.Any<CancellationToken>())
                    .Returns<Result<IReadOnlyList<IssueGitLabDto>>>(_ => throw new InvalidOperationException("x"));
            else
                _gitlab.ListarIssuesAsync("outra", 20, Arg.Any<CancellationToken>())
                    .Returns(Result<IReadOnlyList<IssueGitLabDto>>.Falha(new Erro("gitlab.indisponivel", "Fora.", TipoErro.Failure)));
            Mrs("outra", 3);

            var lista = await ListarAsync();

            lista.Itens.Select(i => i.Issue).Should().Equal(51L);
            var aviso = lista.Avisos.Should().ContainSingle().Subject;
            (aviso.Aplicacao, aviso.Codigo).Should().Be((new IdNomeDto(Outra.Id, "Outra"), "gitlab.indisponivel"));
        }

        // E3c.4: como no GitLab real, a listagem não traz o pipeline; só a leitura da MR individual.
        [Theory, DisplayName("8: o CI do pedido com MR aberta vem da leitura individual; falha vira null com aviso")]
        [InlineData(true)]
        [InlineData(false)]
        public async Task CiDaMrIndividual(bool leu)
        {
            Pedido(51);
            Issues("demo", 10, Issue(51));
            Mrs("demo", 1, Mr(9, 51, ci: null));
            _gitlab.ObterMergeRequestAsync("demo", 1, 9, Arg.Any<CancellationToken>()).Returns(leu
                ? Result<MergeRequestDaAcaoGitLabDto>.Sucesso(new(9, "opened", "hotfix/x", "abc", "success"))
                : Result<MergeRequestDaAcaoGitLabDto>.Falha(new Erro("gitlab.indisponivel", "Fora.", TipoErro.Failure)));

            var lista = await ListarAsync();

            var item = lista.Itens.Should().ContainSingle().Subject;
            (item.Mr!.StatusPipeline, item.Permissoes.PodeAprovar, item.Permissoes.PodeReprovar)
                .Should().Be((leu ? "success" : null, leu, true));
            lista.Avisos.Select(a => a.Codigo).Should().Equal(leu ? [] : ["gitlab.indisponivel"]);
        }

        [Theory, DisplayName("14: decisão em andamento aparece no item e bloqueia aprovar, reprovar e reabrir")]
        [InlineData(TipoAcaoBot.Aprovar, "opened")]
        [InlineData(TipoAcaoBot.Reprovar, "opened")]
        [InlineData(TipoAcaoBot.Reabrir, "closed")]
        public async Task DecisaoEmAndamento(TipoAcaoBot tipo, string estado)
        {
            Pedido(51, porSub: "sub-eu");
            Mor();
            _gravados[0] = _gravados[0] with { DecisaoEmAndamento = tipo };
            Issues("demo", 10, Issue(51));
            Mrs("demo", 1, Mr(9, 51, estado));

            var item = (await ListarAsync()).Itens.Single();

            item.DecisaoEmAndamento.Should().Be(tipo.ToString().ToLowerInvariant());
            item.Permissoes.Should().Be(new PermissoesDoHotfixDto(false, false, false, false, false));
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private static EntregaEntity Entrega(bool hotfix)
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, 7);
            var pessoa = Id(PessoaEntity.Criar("sub", "Fulano", "f@x.com", T0), 3);
            var projeto = Id(ProjetoEntity.Criar(7, 101, "g/api", "api", Stack.Dotnet), 10);
            if (!hotfix)
                return EntregaEntity.Abrir(aplicacao, pessoa,
                    [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)])], T0).Value;

            var pedido = Id(PedidoDeHotfixEntity.Criar(aplicacao, projeto, 42, "Login", ExecutorDoHotfix.Humano, pessoa, T0).Value, 55);
            return EntregaEntity.AbrirHotfix(aplicacao, pessoa, projeto, true, pedido, T0).Value;
        }

        [Theory, DisplayName("tipo na lista; hotfix não tem resumo de liberação nem com Features:E7")]
        [InlineData(true, "hotfix", null)]
        [InlineData(false, "normal", "nao-iniciada")]
        public async Task TipoNaLista(bool hotfix, string tipo, string? liberacao)
        {
            var paginacao = new PaginacaoDto();
            var query = Substitute.For<IListaDeEntregasQuery>();
            query.ListarAsync(paginacao, Arg.Any<FiltroDeEntregas>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
                .Returns(Result<PaginaDto<EntregaDaLista>>.Sucesso(new PaginaDto<EntregaDaLista>
                {
                    Itens = [new EntregaDaLista(Entrega(hotfix), Guid.NewGuid(), "App", [])], Pagina = 1, TamanhoPagina = 10, Total = 1
                }));
            var opcoes = Substitute.For<Esteira.Application.Entregas.IOpcoesDaOrquestracao>();
            opcoes.E4Ligada.Returns(true);
            opcoes.E7Ligada.Returns(true);

            var r = await new ListarEntregasHandler(query, _usuario, opcoes).Handle(new ListarEntregasQuery(paginacao), Ct);

            var item = r.Value.Itens.Single();
            (item.Tipo, item.Liberacao).Should().Be((tipo, liberacao));
        }

        [Theory, DisplayName("tipo na leitura da Entrega")]
        [InlineData(true, "hotfix")]
        [InlineData(false, "normal")]
        public async Task TipoNaEntrega(bool hotfix, string tipo)
        {
            var entrega = Entrega(hotfix);
            var query = Substitute.For<IEntregaQuery>();
            query.ObterAsync(entrega.PublicId, Arg.Any<CancellationToken>())
                .Returns(new EntregaParaLeitura(entrega, Demo.Id, "Demo", "Fulano", []));
            Papel(PapelAplicacao.Membro);

            var r = await new ObterEntregaHandler(query, _autorizacao, Substitute.For<IUrlDoGitLab>()).Handle(new ObterEntregaQuery(entrega.PublicId), Ct);

            r.Value.Tipo.Should().Be(tipo);
        }
    }
}
