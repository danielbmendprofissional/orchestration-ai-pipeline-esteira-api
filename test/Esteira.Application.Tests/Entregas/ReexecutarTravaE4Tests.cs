using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Orquestracao;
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

namespace Esteira.Application.Tests.Entregas
{
    // E4 review (achado 1): a trava do Reexecutar (Ação Confirmada com a pipeline nova ainda não na Etapa) solta pelo prazo configurável.
    // A outra saída (a pipeline nova termina em falha/cancelada) é do webhook: WebhookReexecucaoE4Tests.
    [Trait("Fatia", "E4")]
    public class ReexecutarTravaE4Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const long AppId = 7, PessoaId = 4, ProjetoId = 10;
        private static readonly ContextoDaOrquestracao Contexto = new(AppId, PessoaId);

        private sealed class RelogioFixo(DateTime utc) : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => new(utc, TimeSpan.Zero);
        }

        private sealed class Opcoes(int prazoMinutos) : IOpcoesDaOrquestracao
        {
            public bool E4Ligada => true;
            public int PrazoDaReexecucaoMinutos => prazoMinutos;
        }

        private readonly IAcaoBotRepositorio _acoes = Substitute.For<IAcaoBotRepositorio>();
        private readonly List<AcaoBotEntity> _pedidas = [];
        private readonly FluxoEntity _fluxo;

        public ReexecutarTravaE4Tests()
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, AppId);
            var abriu = Id(PessoaEntity.Criar("sub-abriu", "Quem Abriu", "a@x.com", T0), 3);
            var projeto = Id(ProjetoEntity.Criar(AppId, 101, "grupo/api", "api", Stack.Dotnet), ProjetoId);
            var entrega = Id(EntregaEntity.Abrir(aplicacao, abriu,
                [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)])], T0).Value, 20);
            _fluxo = Id(entrega.Fluxos[0], 30);
            _acoes.AdicionarAsync(Arg.Do<AcaoBotEntity>(a => _pedidas.Add(a)), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private OrquestradorDoFluxo Orquestrador(DateTime agora, int prazoMinutos)
            => new(new Opcoes(prazoMinutos), Substitute.For<IOcupacaoAmbienteRepositorio>(), Substitute.For<IFilaAmbienteRepositorio>(), _acoes,
                Substitute.For<IEntregaRepositorio>(), Substitute.For<IProjetoRepositorio>(), Substitute.For<IUnitOfWork>(), Substitute.For<IAuditoria>(),
                Substitute.For<IPublishEndpoint>(), new RelogioFixo(agora));

        // Etapa hml falhou, Reexecutar pedido, Ação confirmada às 11h30 com a pipeline 777 (o esteira-abrir não chegou).
        private async Task<EtapaFluxoEntity> ReexecutadaEConfirmadaAsync()
        {
            var etapa = _fluxo.Etapa(EtapaDoFluxo.Hml);
            etapa.IniciarExecucao(1, T0.AddMinutes(1)).IsSuccess.Should().BeTrue();
            etapa.AplicarStatusDaPipeline("failed", T0.AddMinutes(2)).IsSuccess.Should().BeTrue();
            (await Orquestrador(T0.AddHours(2), 15).ReexecutarAsync(Contexto, _fluxo, etapa, Ct)).IsSuccess.Should().BeTrue();
            var primeira = _pedidas.Single();
            primeira.Iniciar(T0.AddHours(2)).IsSuccess.Should().BeTrue();
            primeira.RegistrarPipeline(777);
            primeira.Confirmar(T0.AddHours(2)).IsSuccess.Should().BeTrue();
            _acoes.ObterPorChaveAsync(primeira.ChaveIdempotencia, Arg.Any<CancellationToken>()).Returns(primeira);
            return etapa;
        }

        [Theory, DisplayName("review E4 (1): a Reexecução confirmada sem esteira-abrir segue em curso até o prazo e solta depois dele; a tentativa seguinte é pedida")]
        [InlineData(14, false)]
        [InlineData(16, true)]
        public async Task PrazoSoltaATrava(int minutosDepois, bool solta)
        {
            var etapa = await ReexecutadaEConfirmadaAsync();

            var r = await Orquestrador(T0.AddHours(2).AddMinutes(minutosDepois), 15).ReexecutarAsync(Contexto, _fluxo, etapa, Ct);

            r.IsSuccess.Should().Be(solta);
            _pedidas.Should().HaveCount(solta ? 2 : 1);
            if (solta)
                _pedidas[1].ChaveIdempotencia.Should().Be($"{AppId}:{_fluxo.Id}:reexecutar:hml:2");
        }

        [Fact, DisplayName("review E4 (1): o prazo vem da opção (30 min: aos 20 min ainda em curso; aos 31 solta)")]
        public async Task PrazoVemDaOpcao()
        {
            var etapa = await ReexecutadaEConfirmadaAsync();

            (await Orquestrador(T0.AddHours(2).AddMinutes(20), 30).ReexecutarAsync(Contexto, _fluxo, etapa, Ct)).IsSuccess.Should().BeFalse();
            (await Orquestrador(T0.AddHours(2).AddMinutes(31), 30).ReexecutarAsync(Contexto, _fluxo, etapa, Ct)).IsSuccess.Should().BeTrue();
        }
    }
}
