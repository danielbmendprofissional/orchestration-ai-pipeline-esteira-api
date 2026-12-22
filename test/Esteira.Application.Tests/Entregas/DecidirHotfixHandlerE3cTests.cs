using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas.Hotfixes;
using Esteira.Application.Fatias;
using Esteira.Application.Fatias.Consultas;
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
using Microsoft.Extensions.Logging.Testing;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas
{
    // E3c.4 (spec 16, critérios 10-14): aprovar, reprovar e reabrir a MR `hotfix/*`, com o GitLab falso.
    [Trait("Fatia", "E3c")]
    public class DecidirHotfixHandlerE3cTests
    {
        private static readonly DateTime T0 = new(2026, 12, 21, 9, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const long AppId = 7;
        private const string Grupo = "demo";

        private sealed class Relogio : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => new(T0);
        }

        private readonly IAcessoAplicacaoQuery _acesso = Substitute.For<IAcessoAplicacaoQuery>();
        private readonly IAutorizacaoAplicacao _autorizacao = Substitute.For<IAutorizacaoAplicacao>();
        private readonly IPedidoDeHotfixRepositorio _pedidos = Substitute.For<IPedidoDeHotfixRepositorio>();
        private readonly IAplicacaoRepositorio _aplicacoes = Substitute.For<IAplicacaoRepositorio>();
        private readonly IProjetoRepositorio _projetos = Substitute.For<IProjetoRepositorio>();
        private readonly IPessoaRepositorio _pessoas = Substitute.For<IPessoaRepositorio>();
        private readonly IUsuarioAtual _usuario = Substitute.For<IUsuarioAtual>();
        private readonly IGitLab _gitlab = Substitute.For<IGitLab>();
        private readonly IAcaoBotRepositorio _acoes = Substitute.For<IAcaoBotRepositorio>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
        private readonly IAuditoria _auditoria = Substitute.For<IAuditoria>();
        private readonly IPublishEndpoint _publicador = Substitute.For<IPublishEndpoint>();
        private readonly Guid _app = Guid.NewGuid();
        private readonly List<AcaoBotEntity> _todas = [];
        private readonly List<DadosDoRegistro> _registros = [];
        private readonly PessoaEntity _eu = Id(PessoaEntity.Criar("sub-eu", "Eu", "eu@x.com", T0), 3);
        private readonly PessoaEntity _outra = Id(PessoaEntity.Criar("sub-outra", "Outra", "o@x.com", T0), 4);
        private PedidoDeHotfixEntity _pedido = null!;

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        public DecidirHotfixHandlerE3cTests()
        {
            var app = Id(AplicacaoEntity.Criar("Demo", "DEM", 1, Grupo).Value, AppId);
            app.DefinirWorkspace(10, "demo/demo-workspace");
            var projeto = Id(ProjetoEntity.Criar(AppId, 101, "demo/demo-api", "api", Stack.Dotnet), 71);
            _usuario.Id.Returns("sub-eu");
            _acesso.ResolverIdAsync(_app, Arg.Any<CancellationToken>()).Returns(AppId);
            _autorizacao.AutorizarAsync(AppId, OperacaoAplicacao.DecidirFatia, Arg.Any<CancellationToken>()).Returns(Result.Sucesso());
            _aplicacoes.ObterAsync(AppId, Arg.Any<CancellationToken>()).Returns(app);
            _projetos.ProjetosDaAplicacaoAsync(AppId, Arg.Any<CancellationToken>()).Returns([projeto]);
            _pessoas.ObterPorSubAsync("sub-eu", Arg.Any<CancellationToken>()).Returns(_eu);
            PedidoPor(_outra);
            _acoes.ListarDoHotfixAsync(55, Arg.Any<CancellationToken>()).Returns(_ => _todas.ToList());
            _acoes.ObterPorChaveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(c => _todas.FirstOrDefault(a => a.ChaveIdempotencia == c.Arg<string>()));
            _acoes.AdicionarAsync(Arg.Do<AcaoBotEntity>(_todas.Add), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
            _auditoria.When(a => a.Registrar(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<AcaoAuditoria>(), Arg.Any<object?>(), Arg.Any<object?>(), Arg.Any<DadosDoRegistro>()))
                .Do(c => _registros.Add(c.Arg<DadosDoRegistro>()));
            Issue("opened");
            Mrs(Mr(9));
            Individual(9);
        }

        private void PedidoPor(PessoaEntity pessoa)
        {
            var app = Id(AplicacaoEntity.Criar("Demo", "DEM", 1, Grupo).Value, AppId);
            var projeto = Id(ProjetoEntity.Criar(AppId, 101, "demo/demo-api", "api", Stack.Dotnet), 71);
            _pedido = Id(PedidoDeHotfixEntity.Criar(app, projeto, 42, "Login quebrado", ExecutorDoHotfix.Humano, pessoa, T0).Value, 55);
            _pedidos.ObterAsync(AppId, 42, Arg.Any<CancellationToken>()).Returns(_pedido);
        }

        private void Issue(string estado)
            => _gitlab.ListarIssuesAsync(Grupo, 10, Arg.Any<CancellationToken>()).Returns(Result<IReadOnlyList<IssueGitLabDto>>.Sucesso(
                [new IssueGitLabDto(42, "Hotfix: Login quebrado", estado, ["ready-for-human"])]));

        // Como no GitLab real: a listagem não traz o pipeline.
        private static MergeRequestGitLabDto Mr(long iid, string estado = "opened", string branch = "hotfix/login")
            => new(iid, "Corrige", estado, branch, "Fecha #42", null);

        private void Mrs(params MergeRequestGitLabDto[] mrs)
            => _gitlab.ListarMergeRequestsAsync(Grupo, 101, Arg.Any<CancellationToken>())
                .Returns(Result<IReadOnlyList<MergeRequestGitLabDto>>.Sucesso(mrs));

        private void Individual(long iid, string estado = "opened", string? ci = "success")
            => _gitlab.ObterMergeRequestAsync(Grupo, 101, iid, Arg.Any<CancellationToken>())
                .Returns(Result<MergeRequestDaAcaoGitLabDto>.Sucesso(new(iid, estado, "hotfix/login", "abc", ci)));

        private Task<Result<AcoesPedidasDto>> DecidirAsync(TipoAcaoBot tipo, string? texto = null, long issue = 42)
            => new DecidirHotfixHandler(_acesso, _autorizacao, _pedidos, _aplicacoes, _projetos, _pessoas, _usuario, _gitlab, _acoes, _uow,
                _auditoria, _publicador, new Relogio()).Handle(new DecidirHotfixCommand(_app, issue, tipo, texto), Ct);

        private AcaoBotEntity Anterior(TipoAcaoBot tipo, EstadoAcaoBot estado, DateTime quando, int tentativa = 1)
        {
            var acao = AcaoBotEntity.CriarDeHotfix(AppId, 55, 71, 9, tipo, tentativa, 4,
                tipo == TipoAcaoBot.Reprovar ? "faltou teste" : null, quando).Value;
            if (estado != EstadoAcaoBot.Pedida)
                acao.Iniciar(quando);
            if (estado == EstadoAcaoBot.Confirmada)
                acao.Confirmar(quando);
            if (estado == EstadoAcaoBot.Falhou)
                acao.Falhar("x", quando);
            _todas.Add(acao);
            return acao;
        }

        private void Recusa(Result<AcoesPedidasDto> r, string codigo, TipoErro tipo)
        {
            r.IsSuccess.Should().BeFalse();
            (r.Errors[0].Code, r.Errors[0].Type).Should().Be((codigo, tipo));
            _todas.Should().BeEmpty();
        }

        [Fact, DisplayName("10: aprovar com CI verde pede a Ação do bot do pedido, publica e audita")]
        public async Task Aprovar()
        {
            var r = await DecidirAsync(TipoAcaoBot.Aprovar);

            r.IsSuccess.Should().BeTrue();
            var acao = _todas.Should().ContainSingle().Subject;
            (acao.Tipo, acao.Estado, acao.PedidoDeHotfixId, acao.FatiaCodigo, acao.ProjetoId, acao.MrIid, acao.PedidaPorPessoaId, acao.Comentario)
                .Should().Be((TipoAcaoBot.Aprovar, EstadoAcaoBot.Pedida, 55L, null, 71L, 9L, 3L, null));
            acao.ChaveIdempotencia.Should().Be("7:hotfix-55:aprovar:71:9:1");
            r.Value.Acoes.Should().Equal(new AcaoPedidaDto(acao.PublicId, "aprovar", "pedida", "api", 9));
            await _publicador.Received(1).Publish(Arg.Is<AcaoBotPedida>(m => m.AcaoId == acao.PublicId), Arg.Any<CancellationToken>());
            var registro = _registros.Should().ContainSingle().Subject;
            (registro.AplicacaoId, registro.Categoria, registro.ObjetoCodigo, registro.Autoaprovacao, registro.Motivo)
                .Should().Be((AppId, CategoriaAuditoria.Entrega, "#42", false, null));
        }

        [Fact, DisplayName("11: reprovar guarda o comentário na Ação; reabrir age sobre a MR fechada")]
        public async Task ReprovarEReabrir()
        {
            (await DecidirAsync(TipoAcaoBot.Reprovar, "faltou teste")).IsSuccess.Should().BeTrue();
            (_todas.Single().Tipo, _todas.Single().Comentario).Should().Be((TipoAcaoBot.Reprovar, "faltou teste"));

            _todas.Clear();
            Mrs(Mr(7, "closed"), Mr(9, "closed"));
            var r = await DecidirAsync(TipoAcaoBot.Reabrir);

            r.IsSuccess.Should().BeTrue();
            (_todas.Single().Tipo, _todas.Single().MrIid, _todas.Single().Comentario).Should().Be((TipoAcaoBot.Reabrir, 9L, null));
        }

        [Theory, DisplayName("11: reprovar sem comentário (ou longo demais) é recusado, sem Ação")]
        [InlineData(null)]
        [InlineData("  ")]
        [InlineData("longo")]
        public async Task ComentarioObrigatorio(string? comentario)
            => Recusa(await DecidirAsync(TipoAcaoBot.Reprovar, comentario == "longo" ? new string('a', 2001) : comentario),
                "hotfix.comentario-invalido", TipoErro.Validation);

        [Theory, DisplayName("12: CI da MR (leitura individual) não verde: recusa sem Ação")]
        [InlineData("failed")]
        [InlineData("running")]
        [InlineData(null)]
        public async Task CiNaoVerde(string? ci)
        {
            Individual(9, ci: ci);

            Recusa(await DecidirAsync(TipoAcaoBot.Aprovar), "hotfix.ci-nao-verde", TipoErro.Conflict);
        }

        [Theory, DisplayName("12: sem MR no estado que a ação exige, recusa sem Ação")]
        [InlineData(TipoAcaoBot.Aprovar, "closed", "hotfix.sem-mr-aberta")]
        [InlineData(TipoAcaoBot.Aprovar, "merged", "hotfix.sem-mr-aberta")]
        [InlineData(TipoAcaoBot.Reprovar, "closed", "hotfix.sem-mr-aberta")]
        [InlineData(TipoAcaoBot.Reabrir, "opened", "hotfix.sem-mr-fechada")]
        [InlineData(TipoAcaoBot.Reabrir, "merged", "hotfix.sem-mr-fechada")]
        public async Task SemMrNoEstado(TipoAcaoBot tipo, string estado, string codigo)
        {
            Mrs(Mr(9, estado));

            Recusa(await DecidirAsync(tipo, tipo == TipoAcaoBot.Reprovar ? "faltou teste" : null), codigo, TipoErro.Conflict);
        }

        [Fact, DisplayName("12: MR de outra branch e issue fechada não contam")]
        public async Task SoHotfixDeIssueAberta()
        {
            Mrs(Mr(9, branch: "feature/x"));
            Recusa(await DecidirAsync(TipoAcaoBot.Aprovar), "hotfix.sem-mr-aberta", TipoErro.Conflict);

            Mrs(Mr(9));
            Issue("closed");
            Recusa(await DecidirAsync(TipoAcaoBot.Aprovar), "hotfix.sem-mr-aberta", TipoErro.Conflict);
        }

        [Fact, DisplayName("12: a MR individual já não está aberta: recusa o aprovar")]
        public async Task IndividualFechada()
        {
            Individual(9, "closed");

            Recusa(await DecidirAsync(TipoAcaoBot.Aprovar), "hotfix.sem-mr-aberta", TipoErro.Conflict);
        }

        [Fact, DisplayName("12: GitLab fora não cria Ação")]
        public async Task GitLabFora()
        {
            _gitlab.ListarMergeRequestsAsync(Grupo, 101, Arg.Any<CancellationToken>()).Returns(
                Result<IReadOnlyList<MergeRequestGitLabDto>>.Falha(new Erro("gitlab.indisponivel", "x", TipoErro.Failure)));

            Recusa(await DecidirAsync(TipoAcaoBot.Aprovar), "gitlab.indisponivel", TipoErro.Failure);
        }

        [Fact, DisplayName("pedido que a Esteira não fez: 404")]
        public async Task SemPedido()
            => Recusa(await DecidirAsync(TipoAcaoBot.Aprovar, issue: 99), "hotfix.nao-encontrado", TipoErro.NotFound);

        [Fact, DisplayName("sem o papel, a autorização recusa antes de ler o GitLab")]
        public async Task SemPapel()
        {
            _autorizacao.AutorizarAsync(AppId, OperacaoAplicacao.DecidirFatia, Arg.Any<CancellationToken>())
                .Returns(Result.Falha(AutorizacaoAplicacao.PapelInsuficiente));

            Recusa(await DecidirAsync(TipoAcaoBot.Aprovar), "acesso.papel-insuficiente", TipoErro.Forbidden);
            await _gitlab.DidNotReceiveWithAnyArgs().ListarIssuesAsync(default!, default, default);
        }

        [Fact, DisplayName("13: quem pediu não aprova (403), mas reprova")]
        public async Task QuemPediu()
        {
            PedidoPor(_eu);

            Recusa(await DecidirAsync(TipoAcaoBot.Aprovar, "incidente em produção"), "hotfix.quem-pediu-nao-aprova", TipoErro.Forbidden);
            (await DecidirAsync(TipoAcaoBot.Reprovar, "faltou teste")).IsSuccess.Should().BeTrue();
        }

        [Fact, DisplayName("13: o MOR que pediu precisa de motivo; aprovado é auditado como autoaprovação")]
        public async Task MorQuePediu()
        {
            PedidoPor(_eu);
            _usuario.EhMor.Returns(true);

            Recusa(await DecidirAsync(TipoAcaoBot.Aprovar), "hotfix.motivo-da-aprovacao-invalido", TipoErro.Validation);
            (await DecidirAsync(TipoAcaoBot.Aprovar, "incidente em produção")).IsSuccess.Should().BeTrue();

            _todas.Single().Comentario.Should().BeNull();
            var registro = _registros.Single();
            (registro.Autoaprovacao, registro.Motivo).Should().Be((true, "incidente em produção"));
        }

        [Theory, DisplayName("14: repetir a decisão pendente, ou que terminou durante este pedido, devolve a mesma Ação")]
        [InlineData(EstadoAcaoBot.Pedida, -60)]
        [InlineData(EstadoAcaoBot.Executando, -60)]
        [InlineData(EstadoAcaoBot.Confirmada, 1)]
        [InlineData(EstadoAcaoBot.Falhou, 1)]
        public async Task Repeticao(EstadoAcaoBot estado, int segundos)
        {
            var anterior = Anterior(TipoAcaoBot.Aprovar, estado, T0.AddSeconds(segundos));

            var r = await DecidirAsync(TipoAcaoBot.Aprovar);

            r.IsSuccess.Should().BeTrue();
            r.Value.Acoes.Single().Id.Should().Be(anterior.PublicId);
            _todas.Should().ContainSingle();
        }

        [Theory, DisplayName("14: outra decisão pendente, ou terminada durante este pedido, recusa com 409")]
        [InlineData(EstadoAcaoBot.Pedida, -60)]
        [InlineData(EstadoAcaoBot.Confirmada, 1)]
        public async Task OutraDecisao(EstadoAcaoBot estado, int segundos)
        {
            Anterior(TipoAcaoBot.Aprovar, estado, T0.AddSeconds(segundos));

            var r = await DecidirAsync(TipoAcaoBot.Reprovar, "faltou teste");

            (r.IsSuccess, r.Errors[0].Code, r.Errors[0].Type).Should().Be((false, "hotfix.decisao-em-andamento", TipoErro.Conflict));
            _todas.Should().ContainSingle();
        }

        [Theory, DisplayName("11: decisão antiga (confirmada ou falhada) não impede a tentativa seguinte, como reprovar de novo depois de reabrir")]
        [InlineData(EstadoAcaoBot.Confirmada)]
        [InlineData(EstadoAcaoBot.Falhou)]
        public async Task TentativaSeguinte(EstadoAcaoBot estado)
        {
            Anterior(TipoAcaoBot.Reprovar, estado, T0.AddHours(-1));

            var r = await DecidirAsync(TipoAcaoBot.Reprovar, "ainda falta teste");

            r.IsSuccess.Should().BeTrue();
            _todas.Should().HaveCount(2);
            _todas[1].ChaveIdempotencia.Should().Be("7:hotfix-55:reprovar:71:9:2");
        }

        [Theory, DisplayName("10/11: a Ação do hotfix executa e conclui sem Fatia: merge preso ao sha, sem preview-destroy")]
        [InlineData(TipoAcaoBot.Aprovar)]
        [InlineData(TipoAcaoBot.Reprovar)]
        public async Task Executor(TipoAcaoBot tipo)
        {
            var acao = Anterior(tipo, EstadoAcaoBot.Pedida, T0);
            _acoes.ObterPorPublicIdAsync(acao.PublicId, Arg.Any<CancellationToken>()).Returns(acao);
            _acesso.ObterPublicIdAsync(AppId, Arg.Any<CancellationToken>()).Returns(_app);
            _gitlab.ListarNotasMergeRequestAsync(Grupo, 101, 9, Arg.Any<CancellationToken>()).Returns(Result<IReadOnlyList<string>>.Sucesso([]));
            _gitlab.ComentarMergeRequestAsync(Grupo, 101, 9, Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Result<long>.Sucesso(1));
            _gitlab.MergearMergeRequestAsync(Grupo, 101, 9, "abc", Arg.Any<CancellationToken>())
                .Returns(Result<MergeRequestDaAcaoGitLabDto>.Sucesso(new(9, "merged", "hotfix/login", "abc", "success")));
            _gitlab.FecharMergeRequestAsync(Grupo, 101, 9, Arg.Any<CancellationToken>())
                .Returns(Result<MergeRequestDaAcaoGitLabDto>.Sucesso(new(9, "closed", "hotfix/login", "abc", "success")));
            var progresso = new RegistrarProgressoDaAcao(_acoes, _acesso, _uow, _auditoria, Substitute.For<IDescarteDoPainel>(), new Relogio(),
                Substitute.For<Esteira.Application.Eventos.IPublicadorDeEventos>());
            var contexto = new ContextoGitLabDaAcao(_aplicacoes, _projetos, new FakeLogger<ContextoGitLabDaAcao>());
            var conclusao = new ConclusaoDaAcaoBot(_acoes, _aplicacoes, _projetos, _gitlab, progresso, _publicador, new FakeLogger<ConclusaoDaAcaoBot>());
            var executor = new ExecutorDeAcaoBot(_acoes, _pessoas, _gitlab, progresso, contexto, conclusao, _uow, new Relogio(), new FakeLogger<ExecutorDeAcaoBot>());

            var r = await executor.ExecutarAsync(acao.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.Concluida);
            acao.Estado.Should().Be(EstadoAcaoBot.Confirmada);
            if (tipo == TipoAcaoBot.Aprovar)
                await _gitlab.Received(1).MergearMergeRequestAsync(Grupo, 101, 9, "abc", Arg.Any<CancellationToken>());
            else
                await _gitlab.Received(1).FecharMergeRequestAsync(Grupo, 101, 9, Arg.Any<CancellationToken>());
            await _acoes.DidNotReceiveWithAnyArgs().ListarDaFatiaAsync(default, default!, default);
            _registros.Should().OnlyContain(d => d.Categoria == CategoriaAuditoria.Entrega);
        }
    }
}
