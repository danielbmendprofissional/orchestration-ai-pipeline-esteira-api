using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Orquestracao;
using Esteira.Application.Eventos;
using Esteira.Application.Fatias;
using Esteira.Application.Fatias.Decisoes;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.Fatias;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;
using MassTransit;
using Microsoft.Extensions.Logging.Testing;
using NSubstitute;

namespace Esteira.Application.Tests.Eventos
{
    // E4b.4 (critério 8): a Etapa prd que fica concluida pede a Ação `rotular` na MESMA gravação (mesma transação) que libera a produção.
    [Trait("Fatia", "E4b")]
    public class WebhookRotularE4bTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const string Caminho = "valuto/api";
        private const long ProjetoId = 72;
        private const long PipelineMae = 9001;
        private static readonly DateTime T0 = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);

        private readonly IProjetoDoWebhookQuery _projetos = Substitute.For<IProjetoDoWebhookQuery>();
        private readonly IAcaoBotRepositorio _acoes = Substitute.For<IAcaoBotRepositorio>();
        private readonly IEntregaRepositorio _entregas = Substitute.For<IEntregaRepositorio>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
        private readonly IOpcoesDaEntrega _opcoes = Substitute.For<IOpcoesDaEntrega>();
        private readonly IPublicadorDeEventos _eventos = Substitute.For<IPublicadorDeEventos>();
        private readonly IOrquestradorDoFluxo _orquestrador = Substitute.For<IOrquestradorDoFluxo>();
        private readonly IConsultasDaOrquestracao _consultas = Substitute.For<IConsultasDaOrquestracao>();
        private readonly IOcupacaoAmbienteRepositorio _ocupacoes = Substitute.For<IOcupacaoAmbienteRepositorio>();
        private readonly List<string> _ordem = [];
        private readonly EntregaEntity _entrega;
        private readonly FluxoEntity _fluxo;

        public WebhookRotularE4bTests()
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, 7);
            var pessoa = Id(PessoaEntity.Criar("sub-1", "Fulano", "f@x.com", T0), 3);
            var projeto = Id(ProjetoEntity.Criar(7, 101, Caminho, "api", Stack.Dotnet), ProjetoId);
            _entrega = Id(EntregaEntity.Abrir(aplicacao, pessoa,
                [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B3", true)])], T0).Value, 20);
            _fluxo = Id(_entrega.Fluxos[0], 30);
            foreach (var (etapa, i) in _fluxo.Etapas.Select((e, i) => (e, i)))
                Id(etapa, 300 + i);
            foreach (var etapa in _fluxo.Etapas)
                typeof(EtapaFluxoEntity).GetProperty(nameof(EtapaFluxoEntity.FluxoId), BindingFlags.Instance | BindingFlags.Public)!.SetValue(etapa, 30L);

            _opcoes.E1bLigada.Returns(true);
            _orquestrador.Ativo.Returns(true);
            _consultas.ObterAbertaPorDoFluxoAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns((long?)3);
            _ocupacoes.ObterAsync(ProjetoId, AmbienteDeploy.Producao, Arg.Any<CancellationToken>())
                .Returns(OcupacaoAmbienteEntity.Reservar(null, ProjetoId, AmbienteDeploy.Producao, 30, T0).Value);
            _projetos.ObterAtivoAsync(Caminho, Arg.Any<CancellationToken>()).Returns(new ProjetoDoWebhook(ProjetoId, Guid.NewGuid(), 7, Guid.NewGuid()));
            _acoes.ListarEmExecucaoPorTipoAsync(Arg.Any<TipoAcaoBot>(), Arg.Any<CancellationToken>()).Returns([]);
            _uow.SaveChangesAsync().Returns(_ => { _ordem.Add("commit"); return Task.FromResult(1); });
            _orquestrador.AoLiberarAsync(default!, default, default, default).ReturnsForAnyArgs(_ => { _ordem.Add("liberar"); return Task.FromResult(Result.Sucesso()); });
            _orquestrador.AoConcluirProducaoAsync(default!, default, default).ReturnsForAnyArgs(_ => { _ordem.Add("rotular"); return Task.FromResult(Result.Sucesso()); });

            _fluxo.Etapa(EtapaDoFluxo.Prd).IniciarExecucao(PipelineMae, T0.AddMinutes(1)).IsSuccess.Should().BeTrue();
            _entregas.ObterEtapaPorPipelineAsync(ProjetoId, PipelineMae, Arg.Any<CancellationToken>()).Returns(c =>
                Task.FromResult<EtapaDaPipeline?>(new EtapaDaPipeline(_fluxo.Etapa(EtapaDoFluxo.Prd), _fluxo.PublicId, _entrega.PublicId)));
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

        private TratadorDeWebhookGitLab Tratador()
        {
            var progresso = new RegistrarProgressoDaAcao(_acoes, Substitute.For<IAcessoAplicacaoQuery>(), _uow,
                Substitute.For<IAuditoria>(), Substitute.For<IDescarteDoPainel>(), new Relogio(), _eventos);
            var conclusao = new ConclusaoDaAcaoBot(_acoes, Substitute.For<IAplicacaoRepositorio>(), Substitute.For<IProjetoRepositorio>(),
                Substitute.For<IGitLab>(), progresso, Substitute.For<IPublishEndpoint>(), new FakeLogger<ConclusaoDaAcaoBot>());
            return new TratadorDeWebhookGitLab(_projetos, _acoes, conclusao, Substitute.For<IDescarteDoPainel>(), _eventos,
                new FakeLogger<TratadorDeWebhookGitLab>(), _entregas, _uow, _opcoes, new Relogio(),
                orquestrador: _orquestrador, consultas: _consultas, ocupacoes: _ocupacoes);
        }

        private static string Corpo(string status)
            => $$$"""{"object_attributes":{"id":{{{PipelineMae}}},"status":"{{{status}}}","ref":"fluxo","sha":"abc","finished_at":"2026-12-01 11:00:00 UTC"},"project":{"path_with_namespace":"{{{Caminho}}}"}}""";

        [Fact, DisplayName("8: prd que fica concluida pede a Ação rotular do Fluxo na mesma transação, antes do commit")]
        public async Task PrdConcluida_PedeRotular()
        {
            (await Tratador().TratarAsync("Pipeline Hook", Corpo("success"), Ct)).IsSuccess.Should().BeTrue();

            await _orquestrador.Received(1).AoConcluirProducaoAsync(new ContextoDaOrquestracao(7, 3, OrigemAuditoria.Pipeline), 30, Arg.Any<CancellationToken>());
            Received.InOrder(() =>
            {
                _uow.BeginTransactionAsync();
                _orquestrador.AoConcluirProducaoAsync(Arg.Any<ContextoDaOrquestracao>(), 30, Arg.Any<CancellationToken>());
                _uow.SaveChangesAsync();
                _uow.CommitAsync();
            });
        }

        [Fact, DisplayName("8: prd concluída sem liberar a ocupação (produção é de outro Fluxo) ainda pede a Ação rotular")]
        public async Task PrdConcluida_SemLiberar_PedeRotular()
        {
            _ocupacoes.ObterAsync(ProjetoId, AmbienteDeploy.Producao, Arg.Any<CancellationToken>())
                .Returns(OcupacaoAmbienteEntity.Reservar(null, ProjetoId, AmbienteDeploy.Producao, 99, T0).Value);

            (await Tratador().TratarAsync("Pipeline Hook", Corpo("success"), Ct)).IsSuccess.Should().BeTrue();

            await _orquestrador.DidNotReceiveWithAnyArgs().AoLiberarAsync(default!, default, default, default);
            await _orquestrador.Received(1).AoConcluirProducaoAsync(new ContextoDaOrquestracao(7, 3, OrigemAuditoria.Pipeline), 30, Arg.Any<CancellationToken>());
        }

        [Fact, DisplayName("8: concorrência na gravação da Etapa (sem liberar): o retry não pede a Ação rotular uma segunda vez")]
        public async Task Concorrencia_NaoDuplicaOPedido()
        {
            _ocupacoes.ObterAsync(ProjetoId, AmbienteDeploy.Producao, Arg.Any<CancellationToken>())
                .Returns(OcupacaoAmbienteEntity.Reservar(null, ProjetoId, AmbienteDeploy.Producao, 99, T0).Value);
            var chamadas = 0;
            _uow.SaveChangesAsync().Returns(_ => ++chamadas == 1 ? throw new ConcorrenciaOtimistaException() : Task.FromResult(1));
            _entregas.RecarregarAsync(Arg.Any<EtapaFluxoEntity>(), Arg.Any<CancellationToken>()).Returns(_ =>
            {
                var prd = _fluxo.Etapa(EtapaDoFluxo.Prd); // o Reload do EF devolve a linha do banco: Executando e sem o último evento
                typeof(EtapaFluxoEntity).GetProperty(nameof(EtapaFluxoEntity.Estado))!.SetValue(prd, EstadoEtapa.Executando);
                typeof(EtapaFluxoEntity).GetProperty(nameof(EtapaFluxoEntity.UltimoEventoEm))!.SetValue(prd, null);
                return Task.CompletedTask;
            });

            (await Tratador().TratarAsync("Pipeline Hook", Corpo("success"), Ct)).IsSuccess.Should().BeTrue();

            chamadas.Should().Be(2, "houve retry depois da concorrência");
            await _orquestrador.Received(1).AoConcluirProducaoAsync(Arg.Any<ContextoDaOrquestracao>(), 30, Arg.Any<CancellationToken>());
        }

        [Fact, DisplayName("8: dentro da transação, falha ao pedir a Ação rotular não impede a liberação da produção nem o status da Etapa")]
        public async Task FalhaDoRotular_NaoBloqueiaALiberacao()
        {
            _orquestrador.AoConcluirProducaoAsync(default!, default, default, default)
                .ReturnsForAnyArgs(Task.FromResult(Result.Falha(new Erro("x.erro", "x", TipoErro.Conflict))));

            (await Tratador().TratarAsync("Pipeline Hook", Corpo("success"), Ct)).IsSuccess.Should().BeTrue();

            _fluxo.Etapa(EtapaDoFluxo.Prd).Estado.Should().Be(EstadoEtapa.Concluido);
            await _uow.Received(1).CommitAsync();
            await _uow.DidNotReceive().RollbackAsync();
        }

        [Fact, DisplayName("8: prd que falha não pede a Ação rotular")]
        public async Task PrdFalhou_NaoPedeRotular()
        {
            (await Tratador().TratarAsync("Pipeline Hook", Corpo("failed"), Ct)).IsSuccess.Should().BeTrue();

            await _orquestrador.DidNotReceiveWithAnyArgs().AoConcluirProducaoAsync(default!, default, default);
        }
    }
}
