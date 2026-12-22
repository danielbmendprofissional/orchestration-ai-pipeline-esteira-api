using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Notas;
using Esteira.Application.Entregas.Orquestracao;
using Esteira.Application.Entregas.Pipeline;
using Esteira.Application.Common.Paginacao;
using Esteira.Application.Entregas.Queries.Listar;
using Esteira.Application.Entregas.Queries.Obter;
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
    // E3c.1 (spec 16, critérios 21-23): o mínimo de Application para as regras do hotfix valerem.
    [Trait("Fatia", "E3c")]
    public class HotfixE3cTests
    {
        private static readonly DateTime T0 = new(2026, 12, 21, 9, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const long AppId = 7, PessoaId = 4, ProjetoId = 10, FluxoId = 30;
        private const string Sha = "0123456789abcdef0123456789abcdef01234567";

        private readonly IAcaoBotRepositorio _acoes = Substitute.For<IAcaoBotRepositorio>();
        private readonly IEntregaRepositorio _entregas = Substitute.For<IEntregaRepositorio>();
        private readonly IProjetoRepositorio _projetos = Substitute.For<IProjetoRepositorio>();
        private readonly IOcupacaoAmbienteRepositorio _ocupacoes = Substitute.For<IOcupacaoAmbienteRepositorio>();
        private readonly IOpcoesDaOrquestracao _opcoes = Substitute.For<IOpcoesDaOrquestracao>();
        private readonly ProjetoEntity _projeto = Id(ProjetoEntity.Criar(AppId, 101, "grupo/api", "api", Stack.Dotnet), ProjetoId);
        private readonly EntregaEntity _entrega;
        private readonly FluxoEntity _fluxo;

        public HotfixE3cTests()
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, AppId);
            var pessoa = Id(PessoaEntity.Criar("sub-abriu", "Quem Abriu", "a@x.com", T0), 3);
            var pedido = Id(PedidoDeHotfixEntity.Criar(aplicacao, _projeto, 42, "Login quebrado", ExecutorDoHotfix.Humano, pessoa, T0).Value, 55);
            _entrega = Id(EntregaEntity.AbrirHotfix(aplicacao, pessoa, _projeto, true, pedido, T0).Value, 20);
            _fluxo = Id(_entrega.Fluxos[0], FluxoId);
            _fluxo.RegistrarSha(Sha);

            _projetos.ObterPorIdAsync(ProjetoId, Arg.Any<CancellationToken>()).Returns(_projeto);
            _entregas.ObterFluxoParaDisparoAsync(FluxoId, Arg.Any<CancellationToken>()).Returns(new FluxoParaDisparo(_fluxo, _entrega.PublicId));
            _entregas.ObterPorPublicIdAsync(_entrega.PublicId, Arg.Any<CancellationToken>()).Returns(_entrega);
            _ocupacoes.ReservarAsync(default, default, default, default, default).ReturnsForAnyArgs(Result.Sucesso());
            _ocupacoes.LiberarAsync(default, default, default, default).ReturnsForAnyArgs(Result.Sucesso());
            _opcoes.E4Ligada.Returns(true);
            _opcoes.E4bLigada.Returns(true);
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private OrquestradorDoFluxo Orquestrador()
        {
            var fila = Substitute.For<IFilaAmbienteRepositorio>();
            fila.ListarAsync(default, default, default).ReturnsForAnyArgs(Task.FromResult<IReadOnlyList<FilaAmbienteEntity>>([]));
            return new(_opcoes, _ocupacoes, fila, _acoes, _entregas, _projetos, Substitute.For<IUnitOfWork>(), Substitute.For<IAuditoria>(),
                Substitute.For<IPublishEndpoint>(), TimeProvider.System);
        }

        private void ConcluirProducao()
        {
            _fluxo.Etapa(EtapaDoFluxo.Qa).Pular("p", "m", T0);
            _fluxo.Etapa(EtapaDoFluxo.Hml).Pular("p", "m", T0);
            _fluxo.Etapa(EtapaDoFluxo.Prd).IniciarExecucao(5, T0).IsSuccess.Should().BeTrue();
            _fluxo.Etapa(EtapaDoFluxo.Prd).AplicarStatusDaPipeline("success", T0.AddMinutes(5)).IsSuccess.Should().BeTrue();
        }

        [Fact, DisplayName("21: ao reservar a produção, o hotfix recebe o PATCH da maior versão publicada")]
        public async Task ReservaDaProducaoUsaPatch()
        {
            _entregas.ListarVersoesDoProjetoAsync(ProjetoId, Arg.Any<CancellationToken>()).Returns(["1.0.0", "1.4.2", "1.3.9"]);

            var r = await Orquestrador().AoConfirmarProducaoAsync(new ContextoDaOrquestracao(AppId, PessoaId), _fluxo, Ct);

            r.IsSuccess.Should().BeTrue();
            _fluxo.Versao.Should().Be("1.4.3");
        }

        [Theory, DisplayName("22: produção concluída encerra a Entrega de hotfix (com e sem Features:E7)")]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ConcluirEncerra(bool e7)
        {
            _opcoes.E7Ligada.Returns(e7);
            ConcluirProducao();

            var r = await Orquestrador().AoConcluirProducaoAsync(new ContextoDaOrquestracao(AppId, PessoaId), FluxoId, Ct);

            r.IsSuccess.Should().BeTrue();
            _entrega.Situacao.Should().Be(SituacaoEntrega.Encerrada);
            _entrega.LiberacaoDecididaEm.Should().BeNull();
        }

        [Theory, DisplayName("22: nas leituras, o hotfix publicado é concluído com as flags desligadas ou ligadas")]
        [InlineData(false)]
        [InlineData(true)]
        public async Task LeituraDizConcluida(bool e7)
        {
            _opcoes.E7Ligada.Returns(e7);
            ConcluirProducao();
            var lista = Substitute.For<IListaDeEntregasQuery>();
            var paginacao = new PaginacaoDto();
            lista.ListarAsync(paginacao, Arg.Any<FiltroDeEntregas>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
                .Returns(Result<PaginaDto<EntregaDaLista>>.Sucesso(new PaginaDto<EntregaDaLista>
                {
                    Itens = [new EntregaDaLista(_entrega, Guid.NewGuid(), "App", [], [], [], [])],
                    Pagina = 1,
                    TamanhoPagina = 10,
                    Total = 1
                }));

            var pagina = await new ListarEntregasHandler(lista, Substitute.For<IUsuarioAtual>(), _opcoes).Handle(new ListarEntregasQuery(paginacao), Ct);

            (pagina.Value.Itens.Single().Estado, pagina.Value.Itens.Single().VezDe).Should().Be(("concluida", (string?)null));
        }

        [Fact, DisplayName("27: a leitura da Entrega de hotfix traz motivo e issue do pedido, mesmo concluída")]
        public async Task LeituraTrazMotivoEIssue()
        {
            ConcluirProducao();
            var query = Substitute.For<IEntregaQuery>();
            query.ObterAsync(_entrega.PublicId, Arg.Any<CancellationToken>()).Returns(new EntregaParaLeitura(
                _entrega, Guid.NewGuid(), "App", "Quem Abriu", [new ProjetoDoFluxo(ProjetoId, _projeto.PublicId, "api", "grupo/api")],
                PedidoDeHotfixIssue: 42, PedidoDeHotfixMotivo: "Login quebrado"));
            var autorizacao = Substitute.For<IAutorizacaoAplicacao>();
            autorizacao.ObterAcessoAsync(AppId, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(true, []));

            var r = await new ObterEntregaHandler(query, autorizacao, Substitute.For<IUrlDoGitLab>(), orquestracao: _opcoes)
                .Handle(new ObterEntregaQuery(_entrega.PublicId), Ct);

            r.Value.Hotfix.Should().NotBeNull();
            (r.Value.Hotfix!.Issue, r.Value.Hotfix.Motivo).Should().Be((42L, "Login quebrado"));
        }

        [Fact, DisplayName("22: o rótulo do hotfix é aceito com a Entrega já encerrada")]
        public async Task RotuloComEntregaEncerrada()
        {
            ConcluirProducao();
            _fluxo.AtribuirVersao(VersaoPublicada.Criar("1.4.3").Value);
            _entrega.EncerrarSeConcluida([]).Should().BeTrue();
            var porCaminho = Substitute.For<IProjetoPorCaminhoQuery>();
            porCaminho.ObterIdAtivoAsync("grupo/api", Arg.Any<CancellationToken>()).Returns(ProjetoId);
            var orquestrador = Substitute.For<IOrquestradorDoFluxo>();
            orquestrador.Ativo.Returns(true);
            var handler = new AbrirPipelineHandler(porCaminho, _entregas, _projetos, _ocupacoes, Substitute.For<IDestinosDaPipelineQuery>(),
                Substitute.For<IUnitOfWork>(), TimeProvider.System, Substitute.For<ITetoCustoDaAplicacaoQuery>(), Substitute.For<IOpcoesDosAgentes>(),
                opcoesDaOrquestracao: _opcoes, orquestrador: orquestrador, deploys: Substitute.For<IDeployRepositorio>());

            var r = await handler.ExecutarAsync(
                new AbrirPipelineEntrada("rotulo", "", _entrega.PublicId, _fluxo.PublicId, Sha, "grupo/api", "77", "1.4.3", null, null, false), Ct);

            r.IsSuccess.Should().BeTrue();
        }

        [Fact, DisplayName("22: o hotfix não gera Notas nem as deixa pendentes")]
        public async Task SemNotas()
        {
            var gitlab = Substitute.For<IGitLab>();
            var notas = Substitute.For<INotasRepositorio>();
            var uow = Substitute.For<IUnitOfWork>();
            var gerador = new GeradorDeNotas(gitlab, Substitute.For<IAplicacaoRepositorio>(), notas, uow, TimeProvider.System);
            _fluxo.Etapa(EtapaDoFluxo.Hml).IniciarExecucao(5, T0).IsSuccess.Should().BeTrue();

            var r = await gerador.GerarAsync(AppId, _fluxo, Ct);

            r.IsSuccess.Should().BeTrue();
            _fluxo.NotasGeradasEm.Should().BeNull();
            await uow.DidNotReceive().SaveChangesAsync();
            gitlab.ReceivedCalls().Should().BeEmpty();
            RegrasDasNotas.Estado(_fluxo).Should().Be("indisponivel");
        }

        [Theory, DisplayName("21: alterar o tipo não aceita patch nem muda o tipo de um hotfix")]
        [InlineData("patch", "fluxo.tipo-invalido")]
        [InlineData("minor", "fluxo.tipo-travado")]
        public async Task AlterarTipo(string tipo, string codigo)
        {
            var autorizacao = Substitute.For<IAutorizacaoAplicacao>();
            autorizacao.ObterAcessoAsync(AppId, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(true, []));
            var pessoas = Substitute.For<IPessoaRepositorio>();
            var usuario = Substitute.For<IUsuarioAtual>();
            usuario.Id.Returns("sub-bia");
            pessoas.ObterPorSubAsync("sub-bia", Arg.Any<CancellationToken>()).Returns(Id(PessoaEntity.Criar("sub-bia", "B", "b@x.com", T0), PessoaId));
            var handler = new AlterarTipoDaMudancaHandler(_entregas, autorizacao, pessoas, Substitute.For<IUnitOfWork>(), Substitute.For<IAuditoria>(), usuario);

            var r = await handler.Handle(new AlterarTipoDaMudancaCommand(_entrega.PublicId, _fluxo.PublicId, tipo), Ct);

            r.Errors.Should().ContainSingle().Which.Code.Should().Be(codigo);
            _fluxo.TipoMudanca.Should().Be(TipoMudanca.Patch);
        }
    }
}
