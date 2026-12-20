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
    // E7b.3 (critérios 4, 12 e 13): o fim da pipeline `flag` de uma Fatia liberada depois, Reexecutar/Reaplicar (AplicarFlags, nunca Liberar) e o Desligar.
    // B2 (api 10 + front 11, o front depende da api), liberada depois: a Ação da api (500) roda primeiro, a do front (501) depende dela.
    [Trait("Fatia", "E7b")]
    public class LiberadaDepoisPosPipelineE7bTests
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
        private readonly AcaoBotEntity _acaoApi, _acaoFront;
        private readonly List<AcaoBotEntity> _adicionadas = [];
        private long _proximoId = 600;

        public LiberadaDepoisPosPipelineE7bTests()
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
            _projetos.DependenciasDaAplicacaoAsync(AppId, Arg.Any<CancellationToken>()).Returns([DependenciaProjetoEntity.Criar(Front, Api).Value]);

            // Liberar depois: Ligado=true e aplicando nos dois Projetos, Fatia em liberando com LiberadaDepois.
            _b2 = LiberacaoDaFatiaEntity.Criar(AppId, EntregaId, "B2", false, T0);
            _b2.LiberarDepois("sub-9", "Beto", T0.AddDays(2)).IsSuccess.Should().BeTrue();
            foreach (var p in new[] { Api, Front })
                _flags[p] = FlagDoAmbienteEntity.Criar(p, "B2", true, "sub-9", T0.AddDays(2));

            _acaoApi = Id(AcaoBotEntity.CriarDeFluxo(AppId, Api, 30, TipoAcaoBot.AplicarFlags, AmbienteDeploy.Producao, 0, 3, T0, "B2").Value, 500);
            _acaoApi.Iniciar(T0);
            _acaoApi.RegistrarPipeline(9701);
            _acaoFront = Id(AcaoBotEntity.CriarDeFluxo(AppId, Front, 31, TipoAcaoBot.AplicarFlags, AmbienteDeploy.Producao, 0, 3, T0, "B2", dependeDeAcaoId: 500).Value, 501);

            _liberacoes.ObterEntregaDoFluxoAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(_entrega);
            _liberacoes.ObterEntregaAsync(EntregaId, Arg.Any<CancellationToken>()).Returns(_entrega);
            _liberacoes.ObterAsync(AppId, "B2", Arg.Any<CancellationToken>()).Returns(_b2);
            _liberacoes.ListarDaEntregaAsync(EntregaId, Arg.Any<CancellationToken>()).Returns(_ => (IReadOnlyList<LiberacaoDaFatiaEntity>)[_b2]);
            _liberacoes.ObterFlagAsync(Arg.Any<long>(), "B2", Arg.Any<CancellationToken>()).Returns(c => _flags.GetValueOrDefault(c.ArgAt<long>(0)));
            _acoes.ListarDependentesAsync(500, Arg.Any<CancellationToken>()).Returns(_ => (IReadOnlyList<AcaoBotEntity>)[_acaoFront]);
            _acoes.ObterPorChaveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(c => new[] { _acaoApi, _acaoFront }.Concat(_adicionadas).FirstOrDefault(a => a.ChaveIdempotencia == c.ArgAt<string>(0)));
            _acoes.When(a => a.AdicionarAsync(Arg.Any<AcaoBotEntity>(), Arg.Any<CancellationToken>())).Do(c => _adicionadas.Add(c.ArgAt<AcaoBotEntity>(0)));
            _uow.SaveChangesAsync().Returns(_ =>
            {
                foreach (var a in _adicionadas.Where(a => a.Id == 0))
                    Id(a, _proximoId++);
                return 1;
            });
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private ControleDeFlags Controle()
            => new(_opcoes, _liberacoes, TimeProvider.System, _projetos, _acoes, Substitute.For<INotasRepositorio>(), _uow, _auditoria, _publicador);

        private static ContextoDaLiberacao Contexto() => new(AppId, 4, "sub-9", "Beto", false, null);

        private int LeiturasPedidas()
            => _publicador.ReceivedCalls().Count(c => c.GetMethodInfo().Name == nameof(IPublishEndpoint.Publish) && c.GetArguments()[0] is AcaoBotPedida { Tipo: "ler-flags" });

        private async Task AplicarComSucessoAteOFimAsync()
        {
            await Controle().AoFimDaPipelineAsync(_acaoApi, true, Ct);
            _acaoFront.Iniciar(T0);
            _acaoFront.RegistrarPipeline(9702);
            await Controle().AoFimDaPipelineAsync(_acaoFront, true, Ct);
        }

        [Fact, DisplayName("4: success da api: flag aplicado, a Fatia segue liberando (o front ainda não aplicou)")]
        public async Task SucessoDoPrimeiroProjetoMantemLiberando()
        {
            var r = await Controle().AoFimDaPipelineAsync(_acaoApi, true, Ct);

            r.IsSuccess.Should().BeTrue();
            (_flags[Api].Estado, _flags[Front].Estado).Should().Be((EstadoDoFlag.Aplicado, EstadoDoFlag.Aplicando));
            _b2.Estado.Should().Be(EstadoLiberacao.Liberando);
        }

        [Fact, DisplayName("4: success do último Projeto: Fatia liberada (LiberadaDepois segue true), todos os flags aplicados e a leitura ler-flags é pedida")]
        public async Task SucessoDeTodosLibera()
        {
            await AplicarComSucessoAteOFimAsync();

            (_flags[Api].Estado, _flags[Front].Estado, _flags[Front].Ligado).Should().Be((EstadoDoFlag.Aplicado, EstadoDoFlag.Aplicado, true));
            (_b2.Estado, _b2.LiberadaDepois).Should().Be((EstadoLiberacao.Liberada, true));
            LeiturasPedidas().Should().BeGreaterThan(0);
        }

        [Fact, DisplayName("4: reentrega do webhook de success não muda nada (Fatia liberada, flag aplicado)")]
        public async Task ReentregaDeSucessoEIdempotente()
        {
            await AplicarComSucessoAteOFimAsync();
            var r = await Controle().AoFimDaPipelineAsync(_acaoFront, true, Ct);

            r.IsSuccess.Should().BeTrue();
            (_b2.Estado, _flags[Front].Estado, _flags[Front].Ligado).Should().Be((EstadoLiberacao.Liberada, EstadoDoFlag.Aplicado, true));
        }

        [Fact, DisplayName("4: failed da api: Fatia falha-ao-liberar, flags falhou com Ligado=true, Ação dependente cancelada, nada restaurado")]
        public async Task FalhaLevaAFalhaAoLiberar()
        {
            var r = await Controle().AoFimDaPipelineAsync(_acaoApi, false, Ct);

            r.IsSuccess.Should().BeTrue();
            _b2.Estado.Should().Be(EstadoLiberacao.FalhaAoLiberar);
            (_flags[Api].Estado, _flags[Api].Ligado, _flags[Front].Estado, _flags[Front].Ligado).Should().Be((EstadoDoFlag.Falhou, true, EstadoDoFlag.Falhou, true));
            _acaoFront.Estado.Should().Be(EstadoAcaoBot.Cancelada);
            _b2.LiberadaDepois.Should().BeTrue();
        }

        [Fact, DisplayName("4: reentrega do webhook de failed é idempotente")]
        public async Task ReentregaDeFalhaEIdempotente()
        {
            await Controle().AoFimDaPipelineAsync(_acaoApi, false, Ct);
            var r = await Controle().AoFimDaPipelineAsync(_acaoApi, false, Ct);

            r.IsSuccess.Should().BeTrue();
            (_b2.Estado, _flags[Api].Ligado).Should().Be((EstadoLiberacao.FalhaAoLiberar, true));
        }

        [Fact, DisplayName("4: Fatia que NÃO está liberando (Desligar/Reaplicar) só aplica o flag, como na E7")]
        public async Task FatiaForaDeLiberandoNaoMuda()
        {
            _b2.MarcarLiberada(T0).IsSuccess.Should().BeTrue();

            await Controle().AoFimDaPipelineAsync(_acaoApi, false, Ct);

            (_b2.Estado, _flags[Api].Estado).Should().Be((EstadoLiberacao.Liberada, EstadoDoFlag.Falhou));
        }

        private async Task FalharAsync()
        {
            await Controle().AoFimDaPipelineAsync(_acaoApi, false, Ct);
            _b2.Estado.Should().Be(EstadoLiberacao.FalhaAoLiberar);
        }

        [Fact, DisplayName("12: Reexecutar a Fatia liberada depois que falhou grava AplicarFlags tentativa 1 (nunca Liberar) e volta a liberando")]
        public async Task ReexecutarGravaAplicarFlags()
        {
            await FalharAsync();

            var r = await Controle().ReexecutarLiberacaoAsync(_entrega, "B2", Contexto(), Ct);

            r.IsSuccess.Should().BeTrue();
            _b2.Estado.Should().Be(EstadoLiberacao.Liberando);
            _adicionadas.Should().HaveCount(2).And.OnlyContain(a => a.Tipo == TipoAcaoBot.AplicarFlags && a.ChaveIdempotencia.EndsWith(":1"));
        }

        [Fact, DisplayName("12: Reaplicar a Fatia liberada depois em falha-ao-liberar grava AplicarFlags tentativa 1 (nunca Liberar) e volta a liberando")]
        public async Task ReaplicarGravaAplicarFlags()
        {
            await FalharAsync();

            var r = await Controle().ReaplicarAsync("B2", Contexto(), Ct);

            r.IsSuccess.Should().BeTrue();
            _b2.Estado.Should().Be(EstadoLiberacao.Liberando);
            _adicionadas.Should().HaveCount(2).And.OnlyContain(a => a.Tipo == TipoAcaoBot.AplicarFlags && a.ChaveIdempotencia.EndsWith(":1"));
        }

        [Fact, DisplayName("12: Fatia que NÃO foi liberada depois mantém a Ação Liberar na Reexecução (E7)")]
        public async Task FatiaDaDecisaoOriginalSegueComLiberar()
        {
            var original = LiberacaoDaFatiaEntity.Criar(AppId, EntregaId, "B2", false, T0);
            original.Decidir("sub-0", "Outro", T0).IsSuccess.Should().BeTrue();
            original.MarcarFalhaAoLiberar().IsSuccess.Should().BeTrue();
            _liberacoes.ObterAsync(AppId, "B2", Arg.Any<CancellationToken>()).Returns(original);
            foreach (var f in _flags.Values)
                f.MarcarFalhou(T0);

            var r = await Controle().ReexecutarLiberacaoAsync(_entrega, "B2", Contexto(), Ct);

            r.IsSuccess.Should().BeTrue();
            _adicionadas.Should().NotBeEmpty().And.OnlyContain(a => a.Tipo == TipoAcaoBot.Liberar);
        }

        [Fact, DisplayName("13: Desligar uma Fatia liberada depois a devolve a aguardando (volta ao menu) e ela pode ser liberada depois de novo")]
        public async Task DesligarDevolveAAguardando()
        {
            await AplicarComSucessoAteOFimAsync();

            var r = await Controle().DesligarAsync("B2", "motivo de desligar B2", Contexto(), Ct);

            r.IsSuccess.Should().BeTrue();
            (_b2.Estado, _b2.LiberadaDepois).Should().Be((EstadoLiberacao.Aguardando, true));
            _b2.PodeLiberarDepois().IsSuccess.Should().BeTrue();
        }
    }
}
