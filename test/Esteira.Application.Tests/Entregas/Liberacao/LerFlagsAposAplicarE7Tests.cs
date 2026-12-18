using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Liberacao;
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
    // E7.5 (critério 18, "depois de cada aplicação"): o fim bem-sucedido de Liberar/AplicarFlags pede a leitura `ler-flags` do Projeto.
    [Trait("Fatia", "E7")]
    public class LerFlagsAposAplicarE7Tests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const long AppId = 7, EntregaId = 20, Api = 10, FluxoApi = 30, PessoaId = 3;
        private static readonly DateTime T0 = new(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc);

        private readonly ILiberacaoRepositorio _liberacoes = Substitute.For<ILiberacaoRepositorio>();
        private readonly IAcaoBotRepositorio _acoes = Substitute.For<IAcaoBotRepositorio>();
        private readonly IPublishEndpoint _publicador = Substitute.For<IPublishEndpoint>();
        private readonly IOpcoesDaOrquestracao _opcoes = Substitute.For<IOpcoesDaOrquestracao>();
        private readonly List<AcaoBotEntity> _adicionadas = [];
        private readonly EntregaEntity _entrega;
        private readonly AcaoBotEntity _liberar;

        public LerFlagsAposAplicarE7Tests()
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, AppId);
            var pessoa = Id(PessoaEntity.Criar("sub-1", "Fulano", "f@x.com", T0), PessoaId);
            var api = Id(ProjetoEntity.Criar(AppId, 101, "g/api", "api", Stack.Dotnet), Api);
            _entrega = Id(EntregaEntity.Abrir(aplicacao, pessoa,
                [new FluxoDaEntrega(api, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)])], T0).Value, EntregaId);
            Id(_entrega.Fluxos[0], FluxoApi);
            typeof(FluxoEntity).GetProperty(nameof(FluxoEntity.EntregaId))!.SetValue(_entrega.Fluxos[0], EntregaId);
            _entrega.Fluxos[0].Etapa(EtapaDoFluxo.Prd).IniciarExecucao(1, T0);
            _entrega.Fluxos[0].Etapa(EtapaDoFluxo.Prd).AplicarStatusDaPipeline("success", T0.AddMinutes(1));
            _entrega.RegistrarDecisaoDeLiberacao("sub-9", T0.AddMinutes(5));

            var lib = LiberacaoDaFatiaEntity.Criar(AppId, EntregaId, "B2", false, T0);
            lib.Decidir("sub-9", "Beto", T0.AddMinutes(5));
            var flag = FlagDoAmbienteEntity.Criar(Api, "B2", true, "sub-9", T0.AddMinutes(5));
            _opcoes.E7Ligada.Returns(true);
            _liberar = Id(AcaoBotEntity.CriarDeFluxo(AppId, Api, FluxoApi, TipoAcaoBot.Liberar, AmbienteDeploy.Producao, 0, PessoaId, T0, "B2").Value, 500);
            _liberar.Iniciar(T0);

            _liberacoes.ObterEntregaDoFluxoAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(_entrega);
            _liberacoes.ObterAsync(AppId, "B2", Arg.Any<CancellationToken>()).Returns(lib);
            _liberacoes.ListarDaEntregaAsync(EntregaId, Arg.Any<CancellationToken>()).Returns([lib]);
            _liberacoes.ObterFlagAsync(Api, "B2", Arg.Any<CancellationToken>()).Returns(flag);
            _acoes.ListarDependentesAsync(500, Arg.Any<CancellationToken>()).Returns([]);
            _acoes.When(a => a.AdicionarAsync(Arg.Any<AcaoBotEntity>(), Arg.Any<CancellationToken>())).Do(c => _adicionadas.Add(c.ArgAt<AcaoBotEntity>(0)));
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private sealed class Relogio : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => new(T0.AddMinutes(30));
        }

        private ControleDeFlags Controle()
            => new(_opcoes, _liberacoes, new Relogio(), Substitute.For<IProjetoRepositorio>(), _acoes, Substitute.For<INotasRepositorio>(),
                Substitute.For<IUnitOfWork>(), Substitute.For<IAuditoria>(), _publicador);

        [Fact, DisplayName("18: Liberar aplicada com sucesso pede a leitura ler-flags do Projeto (mesmo Fluxo, mesma pessoa) e a põe no outbox")]
        public async Task LiberarComSucessoPedeALeitura()
        {
            var r = await Controle().AoFimDaPipelineAsync(_liberar, true, Ct);

            r.IsSuccess.Should().BeTrue();
            var a = _adicionadas.Should().ContainSingle(x => x.Tipo == TipoAcaoBot.LerFlags).Subject;
            (a.ProjetoId, a.FluxoId, a.AplicacaoId, a.PedidaPorPessoaId).Should().Be((Api, (long?)FluxoApi, AppId, PessoaId));
            await _publicador.Received(1).Publish(Arg.Is<AcaoBotPedida>(m => m.AcaoId == a.PublicId && m.Tipo == "ler-flags"), Arg.Any<CancellationToken>());
        }

        [Fact, DisplayName("18: AplicarFlags (Desligar/Reaplicar) com sucesso também pede a leitura")]
        public async Task AplicarFlagsComSucessoPedeALeitura()
        {
            var aplicar = Id(AcaoBotEntity.CriarDeFluxo(AppId, Api, FluxoApi, TipoAcaoBot.AplicarFlags, AmbienteDeploy.Producao, 0, PessoaId, T0, "B2").Value, 501);
            aplicar.Iniciar(T0);
            _acoes.ListarDependentesAsync(501, Arg.Any<CancellationToken>()).Returns([]);

            await Controle().AoFimDaPipelineAsync(aplicar, true, Ct);

            _adicionadas.Should().ContainSingle(x => x.Tipo == TipoAcaoBot.LerFlags);
        }

        [Fact, DisplayName("18: pipeline que falhou não pede a leitura (o estado do banco é a intenção, o humano reexecuta)")]
        public async Task FalhaNaoPedeALeitura()
        {
            await Controle().AoFimDaPipelineAsync(_liberar, false, Ct);

            _adicionadas.Should().BeEmpty();
        }

        [Fact, DisplayName("18: já há uma leitura em curso do Projeto: não pede outra")]
        public async Task LeituraEmCursoNaoPedeOutra()
        {
            _acoes.ExisteEmCursoDoProjetoAsync(Api, TipoAcaoBot.LerFlags, Arg.Any<CancellationToken>()).Returns(true);

            await Controle().AoFimDaPipelineAsync(_liberar, true, Ct);

            _adicionadas.Should().BeEmpty();
        }
    }
}
