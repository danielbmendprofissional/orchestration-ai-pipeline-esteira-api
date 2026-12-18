using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Liberacao;
using Esteira.Application.Entregas.Orquestracao;
using Esteira.Application.Fatias.Decisoes;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.Fatias;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;
using MassTransit;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas.Liberacao
{
    // E7.4: o fim da pipeline `flag` (Ação AplicarFlags do Desligar/Reaplicar). Depois de Desligar B2 (api + frontend): a Ação do front (500) roda primeiro,
    // a da api (501) depende dela. O flag aplica ou falha; a Fatia não muda de estado (Desligar já a devolveu a aguardando).
    [Trait("Fatia", "E7")]
    public class AplicarFlagsPosPipelineE7Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const long AppId = 7, EntregaId = 20, Api = 10, Front = 11;

        private readonly ILiberacaoRepositorio _liberacoes = Substitute.For<ILiberacaoRepositorio>();
        private readonly IProjetoRepositorio _projetos = Substitute.For<IProjetoRepositorio>();
        private readonly IAcaoBotRepositorio _acoes = Substitute.For<IAcaoBotRepositorio>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
        private readonly IAuditoria _auditoria = Substitute.For<IAuditoria>();
        private readonly IPublishEndpoint _publicador = Substitute.For<IPublishEndpoint>();
        private readonly IOpcoesDaOrquestracao _opcoes = Substitute.For<IOpcoesDaOrquestracao>();
        private readonly EntregaEntity _entrega;
        private readonly LiberacaoDaFatiaEntity _b2;
        private readonly Dictionary<long, FlagDoAmbienteEntity> _flags = [];
        private readonly AcaoBotEntity _acaoFront, _acaoApi;
        private readonly List<(string Entidade, DadosDoRegistro Dados)> _auditado = [];

        public AplicarFlagsPosPipelineE7Tests()
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, AppId);
            var pessoa = Id(PessoaEntity.Criar("sub-1", "Fulano", "f@x.com", T0), 3);
            var api = Id(ProjetoEntity.Criar(AppId, 101, "g/api", "api", Stack.Dotnet), Api);
            var front = Id(ProjetoEntity.Criar(AppId, 102, "g/front", "front", Stack.Angular), Front);
            _entrega = Id(EntregaEntity.Abrir(aplicacao, pessoa,
            [
                new FluxoDaEntrega(api, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)]),
                new FluxoDaEntrega(front, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)])
            ], T0).Value, EntregaId);
            Id(_entrega.Fluxos[0], 30);
            Id(_entrega.Fluxos[1], 31);

            _opcoes.E7Ligada.Returns(true);
            _projetos.ProjetosDaAplicacaoAsync(AppId, Arg.Any<CancellationToken>()).Returns([api, front]);

            _b2 = LiberacaoDaFatiaEntity.Criar(AppId, EntregaId, "B2", false, T0);
            foreach (var p in new[] { Api, Front })
            {
                var f = FlagDoAmbienteEntity.Criar(p, "B2", true, "sub-9", T0);
                f.MarcarAplicado(T0);
                f.Desligar("sub-9", T0.AddHours(1)).IsSuccess.Should().BeTrue();
                _flags[p] = f;
            }

            _acaoFront = Id(AcaoBotEntity.CriarDeFluxo(AppId, Front, 31, TipoAcaoBot.AplicarFlags, AmbienteDeploy.Producao, 0, 3, T0, "B2").Value, 500);
            _acaoFront.Iniciar(T0);
            _acaoFront.RegistrarPipeline(9701);
            _acaoApi = Id(AcaoBotEntity.CriarDeFluxo(AppId, Api, 30, TipoAcaoBot.AplicarFlags, AmbienteDeploy.Producao, 0, 3, T0, "B2", dependeDeAcaoId: 500).Value, 501);

            _liberacoes.ObterEntregaDoFluxoAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(_entrega);
            _liberacoes.ObterAsync(AppId, "B2", Arg.Any<CancellationToken>()).Returns(_b2);
            _liberacoes.ListarDaEntregaAsync(EntregaId, Arg.Any<CancellationToken>()).Returns(_ => (IReadOnlyList<LiberacaoDaFatiaEntity>)[_b2]);
            _liberacoes.ObterFlagAsync(Arg.Any<long>(), "B2", Arg.Any<CancellationToken>()).Returns(c => _flags.GetValueOrDefault(c.ArgAt<long>(0)));
            _acoes.ListarDependentesAsync(500, Arg.Any<CancellationToken>()).Returns(_ => (IReadOnlyList<AcaoBotEntity>)[_acaoApi]);
            _auditoria.When(a => a.Registrar(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<AcaoAuditoria>(), Arg.Any<object?>(), Arg.Any<object?>(), Arg.Any<DadosDoRegistro>()))
                .Do(c => _auditado.Add((c.ArgAt<string>(0), c.ArgAt<DadosDoRegistro>(5))));
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private ControleDeFlags Controle()
            => new(_opcoes, _liberacoes, TimeProvider.System, _projetos, _acoes, Substitute.For<INotasRepositorio>(), _uow, _auditoria, _publicador);

        private List<string> Pedidas()
            => [.. _publicador.ReceivedCalls().Where(c => c.GetMethodInfo().Name == nameof(IPublishEndpoint.Publish) && c.GetArguments()[0] is AcaoBotPedida { Tipo: not "ler-flags" })
                .Select(c => ((AcaoBotPedida)c.GetArguments()[0]!).ChaveIdempotencia)];

        [Fact, DisplayName("14: pipeline success do front: flag aplicado, a Fatia segue aguardando e a Ação da api é pedida ao consumer")]
        public async Task SucessoDoFront()
        {
            var r = await Controle().AoFimDaPipelineAsync(_acaoFront, true, Ct);

            r.IsSuccess.Should().BeTrue();
            (_flags[Front].Estado, _flags[Front].Ligado, _flags[Api].Estado).Should().Be((EstadoDoFlag.Aplicado, false, EstadoDoFlag.Aplicando));
            _b2.Estado.Should().Be(EstadoLiberacao.Aguardando);
            Pedidas().Should().Equal(_acaoApi.ChaveIdempotencia);
            _auditado.Should().ContainSingle().Which.Dados.Categoria.Should().Be(CategoriaAuditoria.Liberacao);
        }

        [Fact, DisplayName("14: reentrega do success não repete nada além do idempotente")]
        public async Task ReentregaEIdempotente()
        {
            await Controle().AoFimDaPipelineAsync(_acaoFront, true, Ct);
            var r = await Controle().AoFimDaPipelineAsync(_acaoFront, true, Ct);

            r.IsSuccess.Should().BeTrue();
            _flags[Front].Estado.Should().Be(EstadoDoFlag.Aplicado);
            _b2.Estado.Should().Be(EstadoLiberacao.Aguardando);
        }

        [Fact, DisplayName("14: pipeline failed do front: flag falhou (Ligado=false segue no banco), a Ação da api é cancelada e a Fatia não muda")]
        public async Task FalhaDoFront()
        {
            var r = await Controle().AoFimDaPipelineAsync(_acaoFront, false, Ct);

            r.IsSuccess.Should().BeTrue();
            (_flags[Front].Estado, _flags[Front].Ligado, _flags[Api].Estado, _flags[Api].Ligado).Should().Be((EstadoDoFlag.Falhou, false, EstadoDoFlag.Falhou, false));
            _acaoApi.Estado.Should().Be(EstadoAcaoBot.Cancelada);
            _b2.Estado.Should().Be(EstadoLiberacao.Aguardando);
            Pedidas().Should().BeEmpty();
        }

        [Fact, DisplayName("16: Reaplicar numa Fatia liberada que falha ao aplicar mantém a Fatia liberada e o flag falhou")]
        public async Task ReaplicarQueFalhaMantemAFatia()
        {
            _b2.Decidir("sub-0", "Outro", T0).IsSuccess.Should().BeTrue();
            _b2.MarcarLiberada(T0).IsSuccess.Should().BeTrue();

            await Controle().AoFimDaPipelineAsync(_acaoFront, false, Ct);

            (_b2.Estado, _flags[Front].Estado).Should().Be((EstadoLiberacao.Liberada, EstadoDoFlag.Falhou));
        }
    }
}
