using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Fatias;
using Esteira.Application.Fatias.Decisoes;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.Fatias;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Fatias;
using MassTransit;
using NSubstitute;

namespace Esteira.Application.Tests.Fatias
{
    // P2c.4, critério 11: Reexecutar uma Ação `reabrir` falhada. A MR precisa estar fechada (Fatia em correção) em vez de aberta.
    [Trait("Fatia", "P2c")]
    public class ReexecutarReabrirTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const long AppId = 5;
        private const long Api = 71;
        private const long Front = 72;

        private readonly IAcessoAplicacaoQuery _acesso = Substitute.For<IAcessoAplicacaoQuery>();
        private readonly IAutorizacaoAplicacao _autorizacao = Substitute.For<IAutorizacaoAplicacao>();
        private readonly IPainelAplicacaoQuery _apps = Substitute.For<IPainelAplicacaoQuery>();
        private readonly IPainelDeFatias _painel = Substitute.For<IPainelDeFatias>();
        private readonly IUsuarioAtual _usuario = Substitute.For<IUsuarioAtual>();
        private readonly IPessoaRepositorio _pessoas = Substitute.For<IPessoaRepositorio>();
        private readonly IAcaoBotRepositorio _acoes = Substitute.For<IAcaoBotRepositorio>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
        private readonly IAuditoria _auditoria = Substitute.For<IAuditoria>();
        private readonly IPublishEndpoint _publicador = Substitute.For<IPublishEndpoint>();
        private readonly List<AcaoBotEntity> _adicionadas = [];
        private readonly Guid _appPublicId = Guid.NewGuid();
        private long _proximoId = 100;

        public ReexecutarReabrirTests()
        {
            var app = new AplicacaoNoPainel(_appPublicId, "Valuto", "VAL", "g/valuto", 10, "g/valuto/ws",
                [new ProjetoNoPainel(RepositorioFatia.Api, 20, "g/valuto/api", Api), new ProjetoNoPainel(RepositorioFatia.Frontend, 30, "g/valuto/front", Front)]);
            _usuario.Id.Returns("sub-1");
            _acesso.ResolverIdAsync(_appPublicId, Arg.Any<CancellationToken>()).Returns(AppId);
            _autorizacao.ObterAcessoAsync(AppId, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(true, []));
            _autorizacao.AutorizarAsync(AppId, Arg.Any<OperacaoAplicacao>(), Arg.Any<CancellationToken>()).Returns(Result.Sucesso());
            _apps.ListarVisiveisAsync("sub-1", Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns([app]);
            _pessoas.ObterPorSubAsync("sub-1", Arg.Any<CancellationToken>()).Returns(Definir(PessoaEntity.Criar("sub-1", "Ana", "a@x.com", DateTime.UtcNow), 9));
            Fresco(true, Mr(RepositorioFatia.Api, 3, "closed"), Mr(RepositorioFatia.Frontend, 8, "closed"));
            _acoes.AdicionarAsync(Arg.Do<AcaoBotEntity>(a => _adicionadas.Add(a)), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
            _uow.SaveChangesAsync().Returns(_ =>
            {
                foreach (var a in _adicionadas.Where(a => a.Id == 0))
                    Definir(a, _proximoId++);
                return Task.FromResult(1);
            });
        }

        private static T Definir<T>(T e, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(e, id);
            return e;
        }

        private static MrDaGaveta Mr(RepositorioFatia repo, long iid, string estado)
            => new(repo, iid, "P2 — Review", estado, "feature/p2-x", "success");

        private void Fresco(bool emCorrecao, params MrDaGaveta[] mrs)
        {
            var fatia = new FatiaLida("P2", "Review", "—", true, [RepositorioFatia.Api, RepositorioFatia.Frontend], "alto", true, "specs/x.md", 7,
                new ResultadoDeEstado(EstadoDaFatia.EmRevisao, null, emCorrecao, false), false, new DetalheDaFatia(null, null, [], [], mrs));
            _painel.ObterFrescoAsync(Arg.Any<AplicacaoDoPainel>(), Arg.Any<CancellationToken>())
                .Returns(new ResultadoDoPainel("x", SituacaoDoPainel.Ok, [fatia], DateTimeOffset.UtcNow, false, null));
        }

        private static AcaoBotEntity Acao(
            long id, long projeto, long mr, TipoAcaoBot tipo, EstadoAcaoBot estado, int tentativa = 1, long? dependeDe = null, long? reexecucaoDe = null)
        {
            var acao = AcaoBotEntity.Criar(AppId, "P2", projeto, mr, tipo, tentativa, dependeDe, 9, tipo == TipoAcaoBot.Reprovar ? "Falta teste" : null,
                DateTime.UtcNow, reexecucaoDe).Value;
            Definir(acao, id);
            typeof(AcaoBotEntity).GetProperty(nameof(AcaoBotEntity.Estado))!.SetValue(acao, estado);
            return acao;
        }

        private void Historico(params AcaoBotEntity[] acoes)
        {
            _acoes.ListarDaFatiaAsync(AppId, "P2", Arg.Any<CancellationToken>()).Returns(acoes);
            foreach (var a in acoes)
                _acoes.ObterPorPublicIdAsync(a.PublicId, Arg.Any<CancellationToken>()).Returns(a);
        }

        private Task<Result<AcoesPedidasDto>> Executar(AcaoBotEntity acao)
            => new ReexecutarAcaoHandler(new PreparadorDeDecisao(_acesso, _autorizacao, _apps, _painel, _usuario),
                    _acesso, _autorizacao, _pessoas, _acoes, _uow, _auditoria, _publicador, TimeProvider.System)
                .Handle(new ReexecutarAcaoCommand(_appPublicId, "P2", acao.PublicId), Ct);

        private void NadaGravado()
        {
            _acoes.DidNotReceiveWithAnyArgs().AdicionarAsync(default!, default);
            _publicador.DidNotReceiveWithAnyArgs().Publish(default(AcaoBotPedida)!, default);
            _uow.DidNotReceive().CommitAsync();
        }

        [Fact, DisplayName("11: reabrir da API falhou, Fatia em correção e a do front cancelada: cria as duas com tentativa + 1 e ReexecucaoDeAcaoId")]
        public async Task Recria_api_e_front_cancelada()
        {
            var api = Acao(10, Api, 3, TipoAcaoBot.Reabrir, EstadoAcaoBot.Falhou);
            var front = Acao(11, Front, 8, TipoAcaoBot.Reabrir, EstadoAcaoBot.Cancelada, dependeDe: 10);
            Historico(api, front);

            var r = await Executar(api);

            r.IsSuccess.Should().BeTrue();
            _adicionadas.Select(a => (a.ProjetoId, a.MrIid, a.Tipo, a.ChaveIdempotencia)).Should().Equal(
                (Api, 3L, TipoAcaoBot.Reabrir, "5:P2:reabrir:71:3:2"), (Front, 8L, TipoAcaoBot.Reabrir, "5:P2:reabrir:72:8:2"));
            _adicionadas[0].ReexecucaoDeAcaoId.Should().Be(10);
            _adicionadas[1].ReexecucaoDeAcaoId.Should().Be(11);
            _adicionadas[1].DependeDeAcaoId.Should().Be(_adicionadas[0].Id).And.NotBe(0);
            _adicionadas.Should().OnlyContain(a => a.Comentario == null);
            r.Value.Acoes.Select(a => a.Tipo).Should().OnlyContain(t => t == "reabrir");
        }

        [Fact, DisplayName("11: reabrir do front falhou (API confirmada): cria só a do front")]
        public async Task So_front()
        {
            var api = Acao(10, Api, 3, TipoAcaoBot.Reabrir, EstadoAcaoBot.Confirmada);
            var front = Acao(11, Front, 8, TipoAcaoBot.Reabrir, EstadoAcaoBot.Falhou, dependeDe: 10);
            Historico(api, front);

            var r = await Executar(front);

            r.IsSuccess.Should().BeTrue();
            _adicionadas.Should().ContainSingle().Which.ChaveIdempotencia.Should().Be("5:P2:reabrir:72:8:2");
        }

        [Theory, DisplayName("11: MR aberta ou mergeada (a Fatia deixou de estar em correção) é fatia.sem-mr-fechada (409)")]
        [InlineData("opened")]
        [InlineData("merged")]
        public async Task Sem_mr_fechada(string estadoDaMr)
        {
            var api = Acao(10, Api, 3, TipoAcaoBot.Reabrir, EstadoAcaoBot.Falhou);
            Historico(api);
            Fresco(true, Mr(RepositorioFatia.Api, 3, estadoDaMr), Mr(RepositorioFatia.Frontend, 8, "closed"));

            var r = await Executar(api);

            var erro = r.Errors.Should().ContainSingle().Subject;
            (erro.Code, erro.Type).Should().Be(("fatia.sem-mr-fechada", TipoErro.Conflict));
            NadaGravado();
        }

        [Fact, DisplayName("11: Fatia que saiu de correção é fatia.sem-mr-fechada")]
        public async Task Fora_de_correcao()
        {
            var api = Acao(10, Api, 3, TipoAcaoBot.Reabrir, EstadoAcaoBot.Falhou);
            Historico(api);
            Fresco(false, Mr(RepositorioFatia.Api, 3, "closed"));

            var r = await Executar(api);

            r.Errors.Should().ContainSingle().Which.Code.Should().Be("fatia.sem-mr-fechada");
            NadaGravado();
        }

        [Fact, DisplayName("11: reabrir falhado que não é a última do tipo na MR é acao.nao-reexecutavel")]
        public async Task Nao_e_a_ultima()
        {
            var velha = Acao(10, Api, 3, TipoAcaoBot.Reabrir, EstadoAcaoBot.Falhou, 1);
            var nova = Acao(12, Api, 3, TipoAcaoBot.Reabrir, EstadoAcaoBot.Falhou, 2, reexecucaoDe: 10);
            Historico(velha, nova);

            var r = await Executar(velha);

            r.Errors.Should().ContainSingle().Which.Code.Should().Be("acao.nao-reexecutavel");
            NadaGravado();
        }

        [Theory, DisplayName("11: reabrir que não está falhou não é reexecutável")]
        [InlineData(EstadoAcaoBot.Pedida)]
        [InlineData(EstadoAcaoBot.Confirmada)]
        public async Task Nao_falhou(EstadoAcaoBot estado)
        {
            var acao = Acao(10, Api, 3, TipoAcaoBot.Reabrir, estado);
            Historico(acao);

            var r = await Executar(acao);

            r.Errors.Should().ContainSingle().Which.Code.Should().Be("acao.nao-reexecutavel");
            NadaGravado();
        }

        [Theory, DisplayName("11: sem papel de decisão: 403; reabrir é DecidirFatia")]
        [InlineData(PapelAplicacao.Membro, false)]
        [InlineData(PapelAplicacao.AprovadorTecnico, true)]
        public async Task Papel(PapelAplicacao papel, bool permitido)
        {
            var api = Acao(10, Api, 3, TipoAcaoBot.Reabrir, EstadoAcaoBot.Falhou);
            Historico(api);
            var acesso = new AcessoAplicacao(false, [papel]);
            _autorizacao.ObterAcessoAsync(AppId, Arg.Any<CancellationToken>()).Returns(acesso);
            _autorizacao.AutorizarAsync(AppId, Arg.Any<OperacaoAplicacao>(), Arg.Any<CancellationToken>()).Returns(c =>
                acesso.Pode(c.Arg<OperacaoAplicacao>()) ? Result.Sucesso() : Result.Falha(AutorizacaoAplicacao.PapelInsuficiente));

            var r = await Executar(api);

            if (permitido)
                r.IsSuccess.Should().BeTrue();
            else
            {
                r.Errors.Should().ContainSingle().Which.Code.Should().Be("acesso.papel-insuficiente");
                NadaGravado();
            }
        }

        [Theory, DisplayName("11: outra decisão (aprovar, reprovar ou reabrir) viva recusa com fatia.decisao-em-andamento")]
        [InlineData(TipoAcaoBot.Reprovar)]
        [InlineData(TipoAcaoBot.Aprovar)]
        [InlineData(TipoAcaoBot.Reabrir)]
        public async Task Decisao_em_andamento(TipoAcaoBot outra)
        {
            var falhada = Acao(10, Api, 3, TipoAcaoBot.Reabrir, EstadoAcaoBot.Falhou);
            var viva = Acao(12, Api, outra == TipoAcaoBot.Reabrir ? 4 : 3, outra, EstadoAcaoBot.Pedida);
            Historico(falhada, viva);

            var r = await Executar(falhada);

            r.Errors.Should().ContainSingle().Which.Code.Should().Be("fatia.decisao-em-andamento");
            NadaGravado();
        }
    }
}
