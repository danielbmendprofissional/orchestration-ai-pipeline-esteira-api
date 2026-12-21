using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Liberacao;
using Esteira.Application.Fatias;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas.Liberacao
{
    // E8.3 (critério 3): o reenvio "Pedir a limpeza de novo". Idempotente: já há número, devolve a existente; senão procura pelo título antes de criar.
    [Trait("Fatia", "E8")]
    public class PedirLimpezaHandlerE8Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const long AppId = 7;
        private const string Motivo = "Fatia substituída por outra abordagem";
        private static readonly Guid AppPublica = Guid.NewGuid();

        private readonly IAutorizacaoAplicacao _autorizacao = Substitute.For<IAutorizacaoAplicacao>();
        private readonly IAcessoAplicacaoQuery _acesso = Substitute.For<IAcessoAplicacaoQuery>();
        private readonly IFatiaExcluidaRepositorio _exclusoes = Substitute.For<IFatiaExcluidaRepositorio>();
        private readonly IPedidoDeLimpeza _limpeza = Substitute.For<IPedidoDeLimpeza>();
        private readonly IPainelAplicacaoQuery _apps = Substitute.For<IPainelAplicacaoQuery>();
        private readonly IPainelDeFatias _painel = Substitute.For<IPainelDeFatias>();
        private readonly IUsuarioAtual _usuario = Substitute.For<IUsuarioAtual>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
        private readonly IAuditoria _auditoria = Substitute.For<IAuditoria>();
        private readonly IOpcoesDaEntrega _opcoes = Substitute.For<IOpcoesDaEntrega>();
        private readonly FatiaExcluidaEntity _linha = FatiaExcluidaEntity.Excluir(AppId, "B3", true, "sub-9", "Beto", Motivo, T0).Value;
        private AplicacaoNoPainel _app = new(AppPublica, "Valuto", "VAL", "g/valuto", 10, "g/valuto/ws", [new ProjetoNoPainel(RepositorioFatia.Api, 20, "g/valuto/api", 71)]);

        public PedirLimpezaHandlerE8Tests()
        {
            _acesso.ResolverIdAsync(AppPublica, Arg.Any<CancellationToken>()).Returns(AppId);
            _autorizacao.ObterAcessoAsync(AppId, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(false, [PapelAplicacao.AprovadorNegocio]));
            _usuario.Id.Returns("sub-9");
            _usuario.Nome.Returns("Beto");
            _opcoes.E8Ligada.Returns(true);
            _exclusoes.ObterAsync(AppId, "B3", Arg.Any<CancellationToken>()).Returns(_linha);
            _apps.ListarVisiveisAsync("sub-9", Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(_ => new[] { _app });
            _painel.ObterAsync(Arg.Any<AplicacaoDoPainel>(), Arg.Any<CancellationToken>())
                .Returns(new ResultadoDoPainel("k", SituacaoDoPainel.Falha, [], null, false, new Erro("gitlab.indisponivel", "x", TipoErro.Failure)));
            _limpeza.PedirAsync(Arg.Any<DestinoDaLimpeza>(), "B3", Motivo, "Beto", Arg.Any<CancellationToken>()).Returns(Result<long>.Sucesso(55));
        }

        private Task<Result<FatiaExcluidaDto>> Pedir(string codigo = " b3 ")
            => new PedirLimpezaHandler(_autorizacao, _acesso, _exclusoes, _limpeza, _apps, _painel, _usuario, _uow, _auditoria, _opcoes)
                .Handle(new PedirLimpezaCommand(AppPublica, codigo), Ct);

        [Fact, DisplayName("3: exclusão sem número: cria a issue, grava o número, audita e devolve a Fatia excluída com a issue")]
        public async Task Cria()
        {
            var r = await Pedir();

            r.IsSuccess.Should().BeTrue();
            (r.Value.CodigoFatia, r.Value.Estado, r.Value.SemFlag).Should().Be(("B3", "excluida", true));
            r.Value.IssueDeLimpeza.Should().Be(new IssueDeLimpezaDto(55, "/g/valuto/ws/-/issues/55"));
            _linha.IssueDeLimpezaNumero.Should().Be(55);
            await _uow.Received(1).CommitAsync();
            _auditoria.Received(1).Registrar("FatiaExcluida", _linha.PublicId, AcaoAuditoria.Alterou, Arg.Any<object?>(), Arg.Any<object?>(),
                Arg.Is<DadosDoRegistro>(d => d.Verbo!.Contains("limpeza") && d.Categoria == CategoriaAuditoria.Liberacao));
        }

        [Fact, DisplayName("3: já há número: devolve a issue existente, sem procurar nem criar no GitLab e sem gravar")]
        public async Task JaTemNumero()
        {
            _linha.RegistrarIssueDeLimpeza(41);

            var r = await Pedir();

            r.Value.IssueDeLimpeza.Should().Be(new IssueDeLimpezaDto(41, "/g/valuto/ws/-/issues/41"));
            await _limpeza.DidNotReceiveWithAnyArgs().PedirAsync(default!, default!, default!, default!, default);
            await _uow.DidNotReceive().BeginTransactionAsync();
        }

        [Fact, DisplayName("3: GitLab fora: devolve o erro do GitLab e nada é gravado")]
        public async Task GitLabFalha()
        {
            var erro = new Erro("gitlab.indisponivel", "x", TipoErro.Failure);
            _limpeza.PedirAsync(Arg.Any<DestinoDaLimpeza>(), "B3", Motivo, "Beto", Arg.Any<CancellationToken>()).Returns(Result<long>.Falha(erro));

            var r = await Pedir();

            r.Errors[0].Should().Be(erro);
            _linha.IssueDeLimpezaNumero.Should().BeNull();
            await _uow.DidNotReceive().CommitAsync();
        }

        [Fact, DisplayName("3: dois reenvios: a gravação do perdedor bate no token; recarrega e devolve o número do vencedor (nunca 500)")]
        public async Task CorridaDevolveOVencedor()
        {
            _uow.SaveChangesAsync().Returns<Task<int>>(_ => throw new ConcorrenciaOtimistaException());
            var vencedora = FatiaExcluidaEntity.Excluir(AppId, "B3", true, "sub-9", "Beto", Motivo, T0).Value;
            vencedora.RegistrarIssueDeLimpeza(41);
            _exclusoes.ObterAsync(AppId, "B3", Arg.Any<CancellationToken>()).Returns(_linha, vencedora);

            var r = await Pedir();

            r.IsSuccess.Should().BeTrue();
            r.Value.IssueDeLimpeza!.Numero.Should().Be(41);
            await _uow.Received(1).RollbackAsync();
        }

        [Fact, DisplayName("3: sem exclusão da Fatia: 404 exclusao.nao-encontrada")]
        public async Task SemExclusao()
        {
            _exclusoes.ObterAsync(AppId, "B3", Arg.Any<CancellationToken>()).Returns((FatiaExcluidaEntity?)null);

            var r = await Pedir();

            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("exclusao.nao-encontrada", TipoErro.NotFound));
        }

        [Fact, DisplayName("11: com E8 desligada responde 404 como Aplicação inexistente")]
        public async Task E8Desligada()
        {
            _opcoes.E8Ligada.Returns(false);

            var r = await Pedir();

            r.Errors[0].Should().Be(AutorizacaoAplicacao.NaoEncontrada);
        }

        [Fact, DisplayName("6: sem papel de leitura 404; com leitura mas sem o papel de Excluir, 403")]
        public async Task Papeis()
        {
            _autorizacao.ObterAcessoAsync(AppId, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(false, []));
            (await Pedir()).Errors[0].Should().Be(AutorizacaoAplicacao.NaoEncontrada);

            _autorizacao.ObterAcessoAsync(AppId, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(false, [PapelAplicacao.Membro]));
            (await Pedir()).Errors[0].Should().Be(AutorizacaoAplicacao.PapelInsuficiente);
        }

        [Fact, DisplayName("3: Aplicação sem workspace: devolve painel.sem-workspace e não chama o GitLab")]
        public async Task SemWorkspace()
        {
            _app = _app with { WorkspaceId = null, WorkspaceCaminho = null };

            var r = await Pedir();

            r.Errors[0].Code.Should().Be("painel.sem-workspace");
            await _limpeza.DidNotReceiveWithAnyArgs().PedirAsync(default!, default!, default!, default!, default);
        }
    }
}
