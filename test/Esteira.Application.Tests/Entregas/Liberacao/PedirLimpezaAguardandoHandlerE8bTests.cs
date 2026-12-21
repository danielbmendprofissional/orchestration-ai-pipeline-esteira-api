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
    // E8b.2 (critérios 6, 10, 11): o reenvio "Pedir a limpeza de novo" também acha a LiberacaoDaFatia excluída (Fatia que estava aguardando).
    [Trait("Fatia", "E8b")]
    public class PedirLimpezaAguardandoHandlerE8bTests
    {
        private static readonly DateTime T0 = new(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const long AppId = 7;
        private const string Motivo = "Fatia substituída por outra abordagem";
        private static readonly Guid AppPublica = Guid.NewGuid();

        private readonly IAutorizacaoAplicacao _autorizacao = Substitute.For<IAutorizacaoAplicacao>();
        private readonly IAcessoAplicacaoQuery _acesso = Substitute.For<IAcessoAplicacaoQuery>();
        private readonly IFatiaExcluidaRepositorio _exclusoes = Substitute.For<IFatiaExcluidaRepositorio>();
        private readonly ILiberacaoRepositorio _liberacoes = Substitute.For<ILiberacaoRepositorio>();
        private readonly IPedidoDeLimpeza _limpeza = Substitute.For<IPedidoDeLimpeza>();
        private readonly IPainelAplicacaoQuery _apps = Substitute.For<IPainelAplicacaoQuery>();
        private readonly IPainelDeFatias _painel = Substitute.For<IPainelDeFatias>();
        private readonly IUsuarioAtual _usuario = Substitute.For<IUsuarioAtual>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
        private readonly IAuditoria _auditoria = Substitute.For<IAuditoria>();
        private readonly IOpcoesDaEntrega _opcoes = Substitute.For<IOpcoesDaEntrega>();
        private readonly LiberacaoDaFatiaEntity _lib = Excluida();
        private AplicacaoNoPainel _app = new(AppPublica, "Valuto", "VAL", "g/valuto", 10, "g/valuto/ws", [new ProjetoNoPainel(RepositorioFatia.Api, 20, "g/valuto/api", 71)]);

        private static LiberacaoDaFatiaEntity Excluida()
        {
            var lib = LiberacaoDaFatiaEntity.Criar(AppId, 20, "B3", false, T0);
            lib.Excluir("sub-9", "Beto", Motivo, T0).IsSuccess.Should().BeTrue();
            return lib;
        }

        public PedirLimpezaAguardandoHandlerE8bTests()
        {
            _acesso.ResolverIdAsync(AppPublica, Arg.Any<CancellationToken>()).Returns(AppId);
            _autorizacao.ObterAcessoAsync(AppId, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(false, [PapelAplicacao.AprovadorNegocio]));
            _usuario.Id.Returns("sub-9");
            _usuario.Nome.Returns("Beto");
            _opcoes.E8Ligada.Returns(true);
            _opcoes.E8bLigada.Returns(true);
            _liberacoes.ObterAsync(AppId, "B3", Arg.Any<CancellationToken>()).Returns(_lib);
            _apps.ListarVisiveisAsync("sub-9", Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(_ => new[] { _app });
            _painel.ObterAsync(Arg.Any<AplicacaoDoPainel>(), Arg.Any<CancellationToken>())
                .Returns(new ResultadoDoPainel("k", SituacaoDoPainel.Falha, [], null, false, new Erro("gitlab.indisponivel", "x", TipoErro.Failure)));
            _limpeza.PedirAsync(Arg.Any<DestinoDaLimpeza>(), "B3", Motivo, "Beto", Arg.Any<CancellationToken>()).Returns(Result<long>.Sucesso(55));
        }

        private Task<Result<FatiaExcluidaDto>> Pedir()
            => new PedirLimpezaHandler(_autorizacao, _acesso, _exclusoes, _limpeza, _apps, _painel, _usuario, _uow, _auditoria, _opcoes, _liberacoes)
                .Handle(new PedirLimpezaCommand(AppPublica, " b3 "), Ct);

        [Fact, DisplayName("6: sem FatiaExcluida, acha a Liberação excluída: cria a issue, grava o número, audita e devolve")]
        public async Task Cria()
        {
            var r = await Pedir();

            r.IsSuccess.Should().BeTrue();
            (r.Value.CodigoFatia, r.Value.Estado, r.Value.SemFlag).Should().Be(("B3", "excluida", false));
            r.Value.IssueDeLimpeza.Should().Be(new IssueDeLimpezaDto(55, "/g/valuto/ws/-/issues/55"));
            _lib.IssueDeLimpezaNumero.Should().Be(55);
            await _uow.Received(1).CommitAsync();
            _auditoria.Received(1).Registrar("LiberacaoDaFatia", _lib.PublicId, AcaoAuditoria.Alterou, Arg.Any<object?>(), Arg.Any<object?>(),
                Arg.Is<DadosDoRegistro>(d => d.Verbo!.Contains("limpeza") && d.Categoria == CategoriaAuditoria.Liberacao));
        }

        [Fact, DisplayName("6: Liberação já com número: devolve a existente sem chamar o GitLab nem gravar")]
        public async Task JaTemNumero()
        {
            _lib.RegistrarIssueDeLimpeza(41);

            var r = await Pedir();

            r.Value.IssueDeLimpeza.Should().Be(new IssueDeLimpezaDto(41, "/g/valuto/ws/-/issues/41"));
            await _limpeza.DidNotReceiveWithAnyArgs().PedirAsync(default!, default!, default!, default!, default);
            await _uow.DidNotReceive().BeginTransactionAsync();
        }

        [Fact, DisplayName("6: GitLab fora: devolve o erro do GitLab e nada é gravado")]
        public async Task GitLabFalha()
        {
            var erro = new Erro("gitlab.indisponivel", "x", TipoErro.Failure);
            _limpeza.PedirAsync(Arg.Any<DestinoDaLimpeza>(), "B3", Motivo, "Beto", Arg.Any<CancellationToken>()).Returns(Result<long>.Falha(erro));

            var r = await Pedir();

            r.Errors[0].Should().Be(erro);
            _lib.IssueDeLimpezaNumero.Should().BeNull();
        }

        [Fact, DisplayName("10: dois reenvios: a gravação do perdedor bate no token; recarrega e devolve o número do vencedor (nunca 500)")]
        public async Task CorridaDevolveOVencedor()
        {
            _uow.SaveChangesAsync().Returns<Task<int>>(_ => throw new ConcorrenciaOtimistaException());
            var vencedora = Excluida();
            vencedora.RegistrarIssueDeLimpeza(41);
            _liberacoes.ObterAsync(AppId, "B3", Arg.Any<CancellationToken>()).Returns(_lib, vencedora);

            var r = await Pedir();

            r.IsSuccess.Should().BeTrue();
            r.Value.IssueDeLimpeza!.Numero.Should().Be(41);
            await _uow.Received(1).RollbackAsync();
        }

        [Fact, DisplayName("10: corrida sem vencedor com número: 409 exclusao.conflito")]
        public async Task CorridaSemNumero()
        {
            _uow.SaveChangesAsync().Returns<Task<int>>(_ => throw new ConcorrenciaOtimistaException());
            _liberacoes.ObterAsync(AppId, "B3", Arg.Any<CancellationToken>()).Returns(_lib, Excluida()); // recarga: linha limpa, sem número

            var r = await Pedir();

            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("exclusao.conflito", TipoErro.Conflict));
        }

        [Fact, DisplayName("6: sem FatiaExcluida nem Liberação excluída: 404 exclusao.nao-encontrada")]
        public async Task SemNenhuma()
        {
            _liberacoes.ObterAsync(AppId, "B3", Arg.Any<CancellationToken>()).Returns(LiberacaoDaFatiaEntity.Criar(AppId, 20, "B3", false, T0));

            var r = await Pedir();

            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("exclusao.nao-encontrada", TipoErro.NotFound));
        }

        [Fact, DisplayName("6: a FatiaExcluida tem precedência sobre a Liberação")]
        public async Task FatiaExcluidaPrimeiro()
        {
            var linha = FatiaExcluidaEntity.Excluir(AppId, "B3", true, "sub-9", "Beto", Motivo, T0).Value;
            _exclusoes.ObterAsync(AppId, "B3", Arg.Any<CancellationToken>()).Returns(linha);

            var r = await Pedir();

            r.Value.SemFlag.Should().BeTrue();
            linha.IssueDeLimpezaNumero.Should().Be(55);
            _lib.IssueDeLimpezaNumero.Should().BeNull();
        }

        [Fact, DisplayName("11: com E8b desligada a Liberação não é procurada: 404 como na E8")]
        public async Task E8bDesligada()
        {
            _opcoes.E8bLigada.Returns(false);

            var r = await Pedir();

            r.Errors[0].Code.Should().Be("exclusao.nao-encontrada");
            await _limpeza.DidNotReceiveWithAnyArgs().PedirAsync(default!, default!, default!, default!, default);
        }

        [Fact, DisplayName("11: com E8 desligada continua 404 de Aplicação inexistente")]
        public async Task E8Desligada()
        {
            _opcoes.E8Ligada.Returns(false);
            _opcoes.E8bLigada.Returns(false);

            var r = await Pedir();

            r.Errors[0].Should().Be(AutorizacaoAplicacao.NaoEncontrada);
        }
    }
}
