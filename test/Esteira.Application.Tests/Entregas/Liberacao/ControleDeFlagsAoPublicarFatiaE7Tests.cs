using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Liberacao;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Entregas;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas.Liberacao
{
    // E7.1 (critério 1): AoPublicarFatiaAsync cria a Liberação da Fatia quando todos os Fluxos dela na Entrega têm a prd concluida; idempotente.
    [Trait("Fatia", "E7")]
    public class ControleDeFlagsAoPublicarFatiaE7Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const long AppId = 7, EntregaId = 20;

        private readonly ILiberacaoRepositorio _liberacoes = Substitute.For<ILiberacaoRepositorio>();
        private readonly IOpcoesDaOrquestracao _opcoes = Substitute.For<IOpcoesDaOrquestracao>();
        private readonly EntregaEntity _entrega;

        public ControleDeFlagsAoPublicarFatiaE7Tests()
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, AppId);
            var pessoa = Id(PessoaEntity.Criar("sub-1", "Fulano", "f@x.com", T0), 3);
            var api = Id(ProjetoEntity.Criar(AppId, 101, "g/api", "api", Stack.Dotnet), 10);
            var front = Id(ProjetoEntity.Criar(AppId, 102, "g/front", "front", Stack.Angular), 11);
            _entrega = Id(EntregaEntity.Abrir(aplicacao, pessoa,
            [
                new FluxoDaEntrega(api, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true), new FatiaDaEntrega("B3", true), new FatiaDaEntrega("B9", false)]),
                new FluxoDaEntrega(front, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)])
            ], T0).Value, EntregaId);
            Id(_entrega.Fluxos[0], 30);
            Id(_entrega.Fluxos[1], 31);
            foreach (var f in _entrega.Fluxos)
                typeof(FluxoEntity).GetProperty(nameof(FluxoEntity.EntregaId))!.SetValue(f, EntregaId);

            _opcoes.E7Ligada.Returns(true);
            _liberacoes.ObterEntregaAsync(EntregaId, Arg.Any<CancellationToken>()).Returns(_entrega);
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private static void Concluir(FluxoEntity f)
        {
            f.Etapa(EtapaDoFluxo.Prd).IniciarExecucao(1, T0).IsSuccess.Should().BeTrue();
            f.Etapa(EtapaDoFluxo.Prd).AplicarStatusDaPipeline("success", T0.AddMinutes(1)).IsSuccess.Should().BeTrue();
        }

        private ControleDeFlags Controle() => new(_opcoes, _liberacoes, new Relogio());

        private List<LiberacaoDaFatiaEntity> Adicionadas()
            => _liberacoes.ReceivedCalls().Where(c => c.GetMethodInfo().Name == nameof(ILiberacaoRepositorio.AdicionarAsync))
                .Select(c => (LiberacaoDaFatiaEntity)c.GetArguments()[0]!).ToList();

        [Fact, DisplayName("1: Fatia com flag de Fluxo único cria a Liberação aguardando; Fatia sem flag cria liberada (sem seleção)")]
        public async Task CriaAguardandoELiberada()
        {
            Concluir(_entrega.Fluxos[0]);

            (await Controle().AoPublicarFatiaAsync(_entrega.Fluxos[0], Ct)).IsSuccess.Should().BeTrue();

            var criadas = Adicionadas();
            criadas.Select(l => (l.CodigoFatia, l.Estado, l.SemFlag, l.AplicacaoId, l.EntregaId)).Should().BeEquivalentTo(
            [
                ("B3", EstadoLiberacao.Aguardando, false, AppId, EntregaId),
                ("B9", EstadoLiberacao.Liberada, true, AppId, EntregaId)
            ]);
        }

        [Fact, DisplayName("1: Fatia api + frontend só cria quando os dois Fluxos têm a prd concluida")]
        public async Task EsperaOUltimoFluxo()
        {
            Concluir(_entrega.Fluxos[0]);
            await Controle().AoPublicarFatiaAsync(_entrega.Fluxos[0], Ct);
            Adicionadas().Select(l => l.CodigoFatia).Should().NotContain("B2");

            _liberacoes.ClearReceivedCalls();
            Concluir(_entrega.Fluxos[1]);
            await Controle().AoPublicarFatiaAsync(_entrega.Fluxos[1], Ct);

            Adicionadas().Select(l => l.CodigoFatia).Should().Equal("B2");
        }

        [Fact, DisplayName("1: reentrega do webhook não duplica: Liberação já existente não é criada de novo")]
        public async Task Idempotente()
        {
            Concluir(_entrega.Fluxos[0]);
            _liberacoes.ObterAsync(AppId, "B3", Arg.Any<CancellationToken>()).Returns(LiberacaoDaFatiaEntity.Criar(AppId, EntregaId, "B3", false, T0));
            _liberacoes.ObterAsync(AppId, "B9", Arg.Any<CancellationToken>()).Returns(LiberacaoDaFatiaEntity.Criar(AppId, EntregaId, "B9", true, T0));

            (await Controle().AoPublicarFatiaAsync(_entrega.Fluxos[0], Ct)).IsSuccess.Should().BeTrue();

            Adicionadas().Should().BeEmpty();
        }

        [Fact, DisplayName("1: Fluxo Superado não cria Liberação")]
        public async Task SuperadoNaoCria()
        {
            _entrega.Fluxos[0].Superar(31, T0);

            await Controle().AoPublicarFatiaAsync(_entrega.Fluxos[0], Ct);

            Adicionadas().Should().BeEmpty();
        }

        [Fact, DisplayName("Features:E7 desligada: não cria nada nem consulta o banco")]
        public async Task SemE7()
        {
            _opcoes.E7Ligada.Returns(false);
            Concluir(_entrega.Fluxos[0]);

            (await Controle().AoPublicarFatiaAsync(_entrega.Fluxos[0], Ct)).IsSuccess.Should().BeTrue();

            _liberacoes.ReceivedCalls().Should().BeEmpty();
        }

        private sealed class Relogio : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => new(T0.AddMinutes(30));
        }
    }
}
