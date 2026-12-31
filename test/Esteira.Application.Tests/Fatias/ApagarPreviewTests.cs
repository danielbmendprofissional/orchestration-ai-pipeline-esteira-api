using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Fatias;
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
using Esteira.Domain.Fatias;
using NSubstitute;

namespace Esteira.Application.Tests.Fatias
{
    // Apagar preview: dispara o preview-destroy e devolve a Fatia a "sem preview".
    [Trait("Fatia", "P2")]
    public class ApagarPreviewTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const long AppId = 5;
        private const long ProjetoFront = 72;

        private readonly IAcessoAplicacaoQuery _acesso = Substitute.For<IAcessoAplicacaoQuery>();
        private readonly IAutorizacaoAplicacao _autorizacao = Substitute.For<IAutorizacaoAplicacao>();
        private readonly IPainelAplicacaoQuery _apps = Substitute.For<IPainelAplicacaoQuery>();
        private readonly IPainelDeFatias _painel = Substitute.For<IPainelDeFatias>();
        private readonly IUsuarioAtual _usuario = Substitute.For<IUsuarioAtual>();
        private readonly IProjetoRepositorio _projetos = Substitute.For<IProjetoRepositorio>();
        private readonly IAplicacaoRepositorio _aplicacoes = Substitute.For<IAplicacaoRepositorio>();
        private readonly IAcaoBotRepositorio _acoes = Substitute.For<IAcaoBotRepositorio>();
        private readonly IGitLab _gitlab = Substitute.For<IGitLab>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
        private readonly IAuditoria _auditoria = Substitute.For<IAuditoria>();
        private readonly Guid _appPublicId = Guid.NewGuid();
        private readonly AplicacaoNoPainel _app;

        public ApagarPreviewTests()
        {
            _app = new AplicacaoNoPainel(_appPublicId, "Valuto", "VAL", "g/valuto", 10, "g/valuto/ws",
                [new ProjetoNoPainel(RepositorioFatia.Api, 20, "g/valuto/api", 71), new ProjetoNoPainel(RepositorioFatia.Frontend, 30, "g/valuto/front", ProjetoFront)]);
            _usuario.Id.Returns("sub-1");
            _acesso.ResolverIdAsync(_appPublicId, Arg.Any<CancellationToken>()).Returns(AppId);
            _autorizacao.AutorizarAsync(AppId, OperacaoAplicacao.AbrirReview, Arg.Any<CancellationToken>()).Returns(Result.Sucesso());
            _apps.ListarVisiveisAsync("sub-1", Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns([_app]);
            Fresco(Ok(Fatia("P2", EstadoDaFatia.EmRevisao, Mr(RepositorioFatia.Frontend, 8))));
            var aplicacao = AplicacaoEntity.Criar("Valuto", "VAL", 10, "g/valuto").Value;
            Definir(aplicacao, AppId);
            _aplicacoes.ObterAsync(AppId, Arg.Any<CancellationToken>()).Returns(aplicacao);
            _projetos.ProjetosDaAplicacaoAsync(AppId, Arg.Any<CancellationToken>())
                .Returns([Definir(ProjetoEntity.Criar(AppId, 30, "g/valuto/front", "front", Stack.Angular), ProjetoFront)]);
            _gitlab.CriarTriggerTokenAsync("g/valuto", 30, Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Result<TriggerTokenGitLabDto>.Sucesso(new TriggerTokenGitLabDto(77, "trg")));
            _gitlab.CriarPipelinePorTriggerAsync("g/valuto", 30, "trg", "main", Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<CancellationToken>())
                .Returns(Result<long>.Sucesso(999));
            _gitlab.ApagarTriggerTokenAsync("g/valuto", 30, 77, Arg.Any<CancellationToken>()).Returns(Result.Sucesso());
        }

        private static T Definir<T>(T e, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(e, id);
            return e;
        }

        private static MrDaGaveta Mr(RepositorioFatia repo, long iid, string estado = "opened", string? pipeline = "success")
            => new(repo, iid, "P2 — Review", estado, "feature/p2-x", pipeline);

        private static FatiaLida Fatia(string codigo, EstadoDaFatia estado, params MrDaGaveta[] mrs) => new(
            codigo, "Review", "—", true, [RepositorioFatia.Api, RepositorioFatia.Frontend], "alto", true, "specs/x.md", 7,
            new ResultadoDeEstado(estado, null, false, false), false, new DetalheDaFatia(null, null, [], [], mrs));

        private static ResultadoDoPainel Ok(params FatiaLida[] fatias) => new("x", SituacaoDoPainel.Ok, fatias, DateTimeOffset.UtcNow, false, null);

        private void Fresco(ResultadoDoPainel r) => _painel.ObterFrescoAsync(Arg.Any<AplicacaoDoPainel>(), Arg.Any<CancellationToken>()).Returns(r);

        private AcaoBotEntity Pedido(EstadoAcaoBot estado)
        {
            var acao = AcaoBotEntity.Criar(AppId, "P2", ProjetoFront, 8, TipoAcaoBot.AbrirReview, 1, null, 9, null, DateTime.UtcNow).Value;
            if (estado != EstadoAcaoBot.Pedida)
                acao.Iniciar(DateTime.UtcNow);
            if (estado == EstadoAcaoBot.Confirmada)
                acao.Confirmar(DateTime.UtcNow);
            _acoes.ListarDaFatiaAsync(AppId, "P2", Arg.Any<CancellationToken>()).Returns([acao]);
            return acao;
        }

        private Task<Result<PreviewApagadoDto>> Executar()
            => new ApagarPreviewHandler(new PreparadorDeDecisao(_acesso, _autorizacao, _apps, _painel, _usuario),
                    _projetos, _aplicacoes, _acoes, _gitlab, _uow, _auditoria, TimeProvider.System)
                .Handle(new ApagarPreviewCommand(_appPublicId, "P2"), Ct);

        [Fact, DisplayName("dispara o preview-destroy, apaga o token e solta o pedido de review")]
        public async Task Apaga()
        {
            var pedido = Pedido(EstadoAcaoBot.Confirmada);
            IReadOnlyDictionary<string, string>? variaveis = null;
            _gitlab.CriarPipelinePorTriggerAsync("g/valuto", 30, "trg", "main", Arg.Do<IReadOnlyDictionary<string, string>>(v => variaveis = v), Arg.Any<CancellationToken>())
                .Returns(Result<long>.Sucesso(999));

            var r = await Executar();

            r.IsSuccess.Should().BeTrue();
            variaveis!["PIPELINE_PROCESS"].Should().Be("preview-destroy");
            variaveis["PREVIEW_FATIA"].Should().Be("p2");
            (pedido.Estado, pedido.CodigoErro).Should().Be((EstadoAcaoBot.Cancelada, AcaoBotEntity.CodigoPreviewApagado));
            await _gitlab.Received(1).ApagarTriggerTokenAsync("g/valuto", 30, 77, Arg.Any<CancellationToken>());
            await _uow.Received(1).SaveChangesAsync();
        }

        [Theory, DisplayName("sem preview pronto é recusa, sem pipeline")]
        [InlineData(EstadoAcaoBot.Pedida, "preview.subindo")]
        [InlineData(EstadoAcaoBot.Executando, "preview.subindo")]
        public async Task Ainda_subindo(EstadoAcaoBot estado, string codigo)
        {
            Pedido(estado);

            var r = await Executar();

            r.Errors[0].Code.Should().Be(codigo);
            await _gitlab.DidNotReceiveWithAnyArgs().CriarTriggerTokenAsync(default!, default, default!, default);
        }

        [Fact, DisplayName("sem pedido de review não há o que apagar")]
        public async Task Sem_preview()
        {
            _acoes.ListarDaFatiaAsync(AppId, "P2", Arg.Any<CancellationToken>()).Returns(Array.Empty<AcaoBotEntity>());

            var r = await Executar();

            r.Errors[0].Code.Should().Be("preview.sem-preview");
        }

        [Fact, DisplayName("se o GitLab recusa a pipeline, o preview continua registrado e o token é apagado")]
        public async Task Falha_na_pipeline()
        {
            var pedido = Pedido(EstadoAcaoBot.Confirmada);
            _gitlab.CriarPipelinePorTriggerAsync("g/valuto", 30, "trg", "main", Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<CancellationToken>())
                .Returns(Result<long>.Falha(new Erro("gitlab.falha", "x", TipoErro.Conflict)));

            var r = await Executar();

            r.IsSuccess.Should().BeFalse();
            pedido.Estado.Should().Be(EstadoAcaoBot.Confirmada);
            await _gitlab.Received(1).ApagarTriggerTokenAsync("g/valuto", 30, 77, Arg.Any<CancellationToken>());
            await _uow.DidNotReceive().SaveChangesAsync();
        }
    }
}
