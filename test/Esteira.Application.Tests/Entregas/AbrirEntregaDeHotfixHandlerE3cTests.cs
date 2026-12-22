using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas.Hotfixes;
using Esteira.Application.Fatias.Decisoes;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.Fatias;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;
using MassTransit;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas
{
    // E3c.5 (spec 16, critérios 15-18): abrir a Entrega de hotfix, com o GitLab falso.
    [Trait("Fatia", "E3c")]
    public class AbrirEntregaDeHotfixHandlerE3cTests
    {
        private static readonly DateTime T0 = new(2026, 12, 22, 9, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const long AppId = 7;
        private const string Grupo = "demo";
        private const string ShaVerde = "1111111111111111111111111111111111111111";
        private const string ShaDoMerge = "2222222222222222222222222222222222222222";

        private sealed class Relogio : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => new(T0);
        }

        private readonly IAcessoAplicacaoQuery _acesso = Substitute.For<IAcessoAplicacaoQuery>();
        private readonly IAutorizacaoAplicacao _autorizacao = Substitute.For<IAutorizacaoAplicacao>();
        private readonly IAplicacaoRepositorio _aplicacoes = Substitute.For<IAplicacaoRepositorio>();
        private readonly IProjetoRepositorio _projetos = Substitute.For<IProjetoRepositorio>();
        private readonly IPessoaRepositorio _pessoas = Substitute.For<IPessoaRepositorio>();
        private readonly IPedidoDeHotfixRepositorio _pedidos = Substitute.For<IPedidoDeHotfixRepositorio>();
        private readonly IEntregaRepositorio _entregas = Substitute.For<IEntregaRepositorio>();
        private readonly IAcaoBotRepositorio _acoes = Substitute.For<IAcaoBotRepositorio>();
        private readonly IGitLab _gitlab = Substitute.For<IGitLab>();
        private readonly IHistoricoDoGitLab _historico = Substitute.For<IHistoricoDoGitLab>();
        private readonly IUsuarioAtual _usuario = Substitute.For<IUsuarioAtual>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
        private readonly IAuditoria _auditoria = Substitute.For<IAuditoria>();
        private readonly IPublishEndpoint _publicador = Substitute.For<IPublishEndpoint>();
        private readonly Guid _app = Guid.NewGuid();
        private readonly List<EntregaEntity> _gravadas = [];
        private readonly List<AcaoBotEntity> _acoesGravadas = [];
        private PedidoDeHotfixEntity _pedido = null!;
        private ProjetoEntity _projeto = null!;

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        public AbrirEntregaDeHotfixHandlerE3cTests()
        {
            var app = Id(AplicacaoEntity.Criar("Demo", "DEM", 1, Grupo).Value, AppId);
            app.DefinirWorkspace(10, "demo/demo-workspace");
            _projeto = Id(ProjetoEntity.Criar(AppId, 101, "demo/demo-api", "api", Stack.Dotnet), 71);
            var quemPediu = Id(PessoaEntity.Criar("sub-outra", "Outra", "o@x.com", T0), 4);
            var eu = Id(PessoaEntity.Criar("sub-eu", "Eu", "eu@x.com", T0), 3);
            _pedido = Id(PedidoDeHotfixEntity.Criar(app, _projeto, 42, "Login quebrado", ExecutorDoHotfix.Humano, quemPediu, T0).Value, 55);

            _usuario.Id.Returns("sub-eu");
            _usuario.Nome.Returns("Eu");
            _acesso.ResolverIdAsync(_app, Arg.Any<CancellationToken>()).Returns(AppId);
            _autorizacao.ObterAcessoAsync(AppId, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(false, [PapelAplicacao.Membro]));
            _aplicacoes.ObterAsync(AppId, Arg.Any<CancellationToken>()).Returns(app);
            _projetos.ProjetosDaAplicacaoAsync(AppId, Arg.Any<CancellationToken>()).Returns([_projeto]);
            _projetos.ObterAmbienteAsync(71, AmbienteDeploy.Qa, Arg.Any<CancellationToken>())
                .Returns(AmbienteProjetoEntity.Criar(71, AmbienteDeploy.Qa, true).Value);
            _pessoas.ObterPorSubAsync("sub-eu", Arg.Any<CancellationToken>()).Returns(eu);
            _pedidos.ObterAsync(AppId, 42, Arg.Any<CancellationToken>()).Returns(_pedido);
            _entregas.AdicionarAsync(Arg.Do<EntregaEntity>(_gravadas.Add), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
            _acoes.AdicionarAsync(Arg.Do<AcaoBotEntity>(_acoesGravadas.Add), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);

            Issue("closed");
            Mrs(new MergeRequestGitLabDto(9, "Corrige", "merged", "hotfix/login", "Fecha #42", null));
            _gitlab.ObterMergeRequestAsync(Grupo, 101, 9, Arg.Any<CancellationToken>())
                .Returns(Result<MergeRequestDaAcaoGitLabDto>.Sucesso(new(9, "merged", "hotfix/login", "abc", "success", ShaDoMerge)));
            _gitlab.ObterUltimoShaVerdeAsync(Grupo, 101, "main", Arg.Any<CancellationToken>()).Returns(Result<string>.Sucesso(ShaVerde));
            _historico.ContemCommitAsync(Grupo, 101, ShaDoMerge, ShaVerde, Arg.Any<CancellationToken>()).Returns(Result<bool>.Sucesso(true));
        }

        private void Issue(string estado)
            => _gitlab.ListarIssuesAsync(Grupo, 10, Arg.Any<CancellationToken>()).Returns(Result<IReadOnlyList<IssueGitLabDto>>.Sucesso(
                [new IssueGitLabDto(42, "Hotfix: Login quebrado", estado, ["ready-for-human"])]));

        private void Mrs(params MergeRequestGitLabDto[] mrs)
            => _gitlab.ListarMergeRequestsAsync(Grupo, 101, Arg.Any<CancellationToken>())
                .Returns(Result<IReadOnlyList<MergeRequestGitLabDto>>.Sucesso(mrs));

        private Task<Result<Guid>> AbrirAsync(long issue = 42)
            => new AbrirEntregaDeHotfixHandler(_acesso, _autorizacao, _aplicacoes, _projetos, _pessoas, _pedidos, _entregas, _acoes, _gitlab,
                _historico, _usuario, _uow, _auditoria, _publicador, new Relogio()).Handle(new AbrirEntregaDeHotfixCommand(_app, issue), Ct);

        private static void Recusa(Result<Guid> r, string codigo, TipoErro tipo)
            => (r.Errors.Should().ContainSingle().Subject.Code, r.Errors[0].Type).Should().Be((codigo, tipo));

        [Fact, DisplayName("15: pedido Pronto cria Entrega hotfix com um Fluxo, sem Fatias, sobre o último SHA verde, e dispara o QA")]
        public async Task Abre()
        {
            var r = await AbrirAsync();

            r.IsSuccess.Should().BeTrue(string.Join(';', r.Errors.Select(e => e.Code)));
            var entrega = _gravadas.Should().ContainSingle().Subject;
            (entrega.Tipo, entrega.PedidoDeHotfixId, entrega.Nome, entrega.PublicId).Should().Be((TipoEntrega.Hotfix, 55L, "Login quebrado", r.Value));
            var fluxo = entrega.Fluxos.Should().ContainSingle().Subject;
            (fluxo.ProjetoId, fluxo.TipoMudanca, fluxo.Sha, fluxo.Fatias.Count).Should().Be((71L, TipoMudanca.Patch, ShaVerde, 0));
            var disparo = _acoesGravadas.Should().ContainSingle().Subject;
            (disparo.Tipo, disparo.Ambiente, disparo.ProjetoId).Should().Be((TipoAcaoBot.DispararFluxo, AmbienteDeploy.Qa, 71L));
            await _publicador.Received(1).Publish(Arg.Any<AcaoBotPedida>(), Arg.Any<CancellationToken>());
            await _uow.Received().CommitAsync();
            _auditoria.Received(1).Registrar("Entrega", entrega.PublicId, AcaoAuditoria.Criou, Arg.Is<object?>(o => o == null), Arg.Any<object?>(), Arg.Any<DadosDoRegistro>());
        }

        [Fact, DisplayName("15: o nome da Entrega é o motivo cortado em 80")]
        public async Task NomeCortado()
        {
            var longo = new string('a', 150);
            var app = Id(AplicacaoEntity.Criar("Demo", "DEM", 1, Grupo).Value, AppId);
            var pedido = Id(PedidoDeHotfixEntity.Criar(app, _projeto, 42, longo, ExecutorDoHotfix.Humano, Id(PessoaEntity.Criar("s", "S", "s@x.com", T0), 4), T0).Value, 55);
            _pedidos.ObterAsync(AppId, 42, Arg.Any<CancellationToken>()).Returns(pedido);
            _gitlab.ListarIssuesAsync(Grupo, 10, Arg.Any<CancellationToken>()).Returns(Result<IReadOnlyList<IssueGitLabDto>>.Sucesso(
                [new IssueGitLabDto(42, $"Hotfix: {longo}", "closed", ["ready-for-human"])]));

            await AbrirAsync();

            _gravadas.Single().Nome.Should().Be(new string('a', 80));
        }

        [Theory, DisplayName("16: pedido que não está Pronto para Entrega no repositório do Projeto é recusado (hotfix.nao-pronto)")]
        [InlineData("opened")]
        [InlineData("closed")]
        public async Task NaoPronto(string estadoDaMr)
        {
            Mrs(new MergeRequestGitLabDto(9, "Corrige", estadoDaMr, "hotfix/login", "Fecha #42", null));

            Recusa(await AbrirAsync(), "hotfix.nao-pronto", TipoErro.Conflict);
            _gravadas.Should().BeEmpty();
        }

        [Fact, DisplayName("16: MR mergeada em outro repositório que não o do Projeto do pedido não conta")]
        public async Task NaoProntoEmOutroRepositorio()
        {
            Mrs();
            _gitlab.ListarMergeRequestsAsync(Grupo, 202, Arg.Any<CancellationToken>()).Returns(
                Result<IReadOnlyList<MergeRequestGitLabDto>>.Sucesso([new MergeRequestGitLabDto(9, "Corrige", "merged", "hotfix/login", "Fecha #42", null)]));

            Recusa(await AbrirAsync(), "hotfix.nao-pronto", TipoErro.Conflict);
        }

        [Fact, DisplayName("17: o último SHA verde da main sem o merge da MR é recusado (hotfix.correcao-sem-pipeline-verde)")]
        public async Task ShaSemOMerge()
        {
            _historico.ContemCommitAsync(Grupo, 101, ShaDoMerge, ShaVerde, Arg.Any<CancellationToken>()).Returns(Result<bool>.Sucesso(false));

            Recusa(await AbrirAsync(), "hotfix.correcao-sem-pipeline-verde", TipoErro.Conflict);
            _gravadas.Should().BeEmpty();
            await _publicador.DidNotReceiveWithAnyArgs().Publish(default(AcaoBotPedida)!, default);
        }

        [Fact, DisplayName("17: main vermelha continua recusando (entrega.main-vermelha)")]
        public async Task MainVermelha()
        {
            _gitlab.ObterUltimoShaVerdeAsync(Grupo, 101, "main", Arg.Any<CancellationToken>())
                .Returns(Result<string>.Falha(new Erro("gitlab.sem-pipeline-verde", "vermelha", TipoErro.NotFound)));

            Recusa(await AbrirAsync(), "entrega.main-vermelha", TipoErro.Conflict);
        }

        [Fact, DisplayName("18: pedido que já tem Entrega aberta responde hotfix.entrega-ja-aberta (409)")]
        public async Task JaAberta()
        {
            _pedidos.ObterEntregaDoPedidoAsync(55, Arg.Any<CancellationToken>()).Returns(Guid.NewGuid());

            Recusa(await AbrirAsync(), "hotfix.entrega-ja-aberta", TipoErro.Conflict);
            _gravadas.Should().BeEmpty();
        }

        [Fact, DisplayName("18: violação do índice único na gravação vira hotfix.entrega-ja-aberta (409), nunca exceção")]
        public async Task CorridaNoIndice()
        {
            _uow.SaveChangesAsync().Returns<Task<int>>(_ => throw new ViolacaoDeUnicidadeException("IX_Entrega_PedidoDeHotfixId"));
            _pedidos.ObterEntregaDoPedidoAsync(55, Arg.Any<CancellationToken>()).Returns(null, Guid.NewGuid());

            Recusa(await AbrirAsync(), "hotfix.entrega-ja-aberta", TipoErro.Conflict);
            await _uow.Received().RollbackAsync();
        }

        [Fact, DisplayName("sem papel na Aplicação: 404; com papel que não abre Entrega: 403; pedido inexistente: 404")]
        public async Task Permissoes()
        {
            _autorizacao.ObterAcessoAsync(AppId, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(false, [PapelAplicacao.Analista]));
            Recusa(await AbrirAsync(), "acesso.papel-insuficiente", TipoErro.Forbidden);

            _autorizacao.ObterAcessoAsync(AppId, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(false, []));
            (await AbrirAsync()).Errors[0].Type.Should().Be(TipoErro.NotFound);

            _autorizacao.ObterAcessoAsync(AppId, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(false, [PapelAplicacao.Membro]));
            Recusa(await AbrirAsync(99), "hotfix.nao-encontrado", TipoErro.NotFound);
        }
    }
}
