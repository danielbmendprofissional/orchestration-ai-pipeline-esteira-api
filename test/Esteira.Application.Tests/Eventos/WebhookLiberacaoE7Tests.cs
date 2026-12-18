using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Liberacao;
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
    // E7.3 (critérios 11 e 12): o webhook da pipeline da Ação `liberar`: success confirma a Ação e chama o controle de flags (flag aplicado,
    // Fatia liberada); failed/canceled falha a Ação e leva a Fatia a falha-ao-liberar. Reentrega não repete. Portas substituídas.
    [Trait("Fatia", "E7")]
    public class WebhookLiberacaoE7Tests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const string Caminho = "valuto/api";
        private const long ProjetoId = 72;
        private const long PipelineLiberacao = 9601;
        private static readonly DateTime T0 = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);

        private readonly IProjetoDoWebhookQuery _projetos = Substitute.For<IProjetoDoWebhookQuery>();
        private readonly IAcaoBotRepositorio _acoes = Substitute.For<IAcaoBotRepositorio>();
        private readonly IEntregaRepositorio _entregas = Substitute.For<IEntregaRepositorio>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
        private readonly IOpcoesDaEntrega _opcoes = Substitute.For<IOpcoesDaEntrega>();
        private readonly IOpcoesDaOrquestracao _opcoesOrq = Substitute.For<IOpcoesDaOrquestracao>();
        private readonly IPublicadorDeEventos _eventos = Substitute.For<IPublicadorDeEventos>();
        private readonly IControleDeFlags _controle = Substitute.For<IControleDeFlags>();
        private readonly EntregaEntity _entrega;
        private readonly FluxoEntity _fluxo;
        private readonly AcaoBotEntity _acao;
        private readonly Guid _aplicacaoPublica = Guid.NewGuid();

        public WebhookLiberacaoE7Tests()
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, 7);
            var pessoa = Id(PessoaEntity.Criar("sub-1", "Fulano", "f@x.com", T0), 3);
            var projeto = Id(ProjetoEntity.Criar(7, 101, Caminho, "api", Stack.Dotnet), ProjetoId);
            _entrega = Id(EntregaEntity.Abrir(aplicacao, pessoa,
                [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B3", true)])], T0).Value, 20);
            _fluxo = Id(_entrega.Fluxos[0], 30);

            _opcoes.E1bLigada.Returns(true);
            _opcoesOrq.E7Ligada.Returns(true);
            _projetos.ObterAtivoAsync(Caminho, Arg.Any<CancellationToken>()).Returns(new ProjetoDoWebhook(ProjetoId, Guid.NewGuid(), 7, _aplicacaoPublica));
            _acoes.ListarEmExecucaoPorTipoAsync(Arg.Any<TipoAcaoBot>(), Arg.Any<CancellationToken>()).Returns([]);

            _acao = Id(AcaoBotEntity.CriarDeFluxo(7, ProjetoId, 30, TipoAcaoBot.Liberar, AmbienteDeploy.Producao, 0, 3, T0, "B3").Value, 1);
            _acao.Iniciar(T0);
            _acao.RegistrarPipeline(PipelineLiberacao);
            _acoes.ObterPorPipelineAsync(ProjetoId, PipelineLiberacao, TipoAcaoBot.Liberar, Arg.Any<CancellationToken>()).Returns(_acao);
            _acoes.ObterPorPublicIdAsync(_acao.PublicId, Arg.Any<CancellationToken>()).Returns(_acao);
            _entregas.ObterFluxoParaDisparoAsync(30, Arg.Any<CancellationToken>()).Returns(new FluxoParaDisparo(_fluxo, _entrega.PublicId));
            _controle.AoFimDaPipelineAsync(Arg.Any<AcaoBotEntity>(), Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(Result.Sucesso());
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private sealed class Relogio : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => new(T0.AddMinutes(90));
        }

        private TratadorDeWebhookGitLab Tratador()
        {
            var progresso = new RegistrarProgressoDaAcao(_acoes, Substitute.For<IAcessoAplicacaoQuery>(), _uow,
                Substitute.For<IAuditoria>(), Substitute.For<IDescarteDoPainel>(), new Relogio(), _eventos);
            var conclusao = new ConclusaoDaAcaoBot(_acoes, Substitute.For<IAplicacaoRepositorio>(), Substitute.For<IProjetoRepositorio>(),
                Substitute.For<IGitLab>(), progresso, Substitute.For<IPublishEndpoint>(), new FakeLogger<ConclusaoDaAcaoBot>());
            return new TratadorDeWebhookGitLab(_projetos, _acoes, conclusao, Substitute.For<IDescarteDoPainel>(), _eventos,
                new FakeLogger<TratadorDeWebhookGitLab>(), _entregas, _uow, _opcoes, new Relogio(),
                opcoesDaOrquestracao: _opcoesOrq, controleDeFlags: _controle);
        }

        private static string Corpo(string status)
            => $$$"""{"object_attributes":{"id":{{{PipelineLiberacao}}},"status":"{{{status}}}","ref":"fluxo/x","sha":"abc","finished_at":"2026-12-01 11:00:00 UTC"},"project":{"path_with_namespace":"{{{Caminho}}}"}}""";

        private async Task Tratar(string status) => (await Tratador().TratarAsync("Pipeline Hook", Corpo(status), Ct)).IsSuccess.Should().BeTrue();

        [Fact, DisplayName("11: success da pipeline liberacao chama o controle (sucesso), confirma a Ação e avisa a Entrega")]
        public async Task Success()
        {
            await Tratar("success");

            await _controle.Received(1).AoFimDaPipelineAsync(_acao, true, Arg.Any<CancellationToken>());
            _acao.Estado.Should().Be(EstadoAcaoBot.Confirmada);
            await _uow.Received(1).SaveChangesAsync();
            await _eventos.Received(1).PublicarAsync(Arg.Is<EntregaAtualizada>(e => e.EntregaId == _entrega.PublicId && e.FluxoId == _fluxo.PublicId), Arg.Any<CancellationToken>());
        }

        [Theory, DisplayName("12: failed ou canceled chama o controle (falha), falha a Ação com liberacao.pipeline-falhou e avisa a Entrega")]
        [InlineData("failed")]
        [InlineData("canceled")]
        public async Task Falha(string status)
        {
            await Tratar(status);

            await _controle.Received(1).AoFimDaPipelineAsync(_acao, false, Arg.Any<CancellationToken>());
            _acao.Estado.Should().Be(EstadoAcaoBot.Falhou);
            _acao.CodigoErro.Should().Be("liberacao.pipeline-falhou");
            await _eventos.Received(1).PublicarAsync(Arg.Is<EntregaAtualizada>(e => e.EntregaId == _entrega.PublicId), Arg.Any<CancellationToken>());
        }

        [Theory, DisplayName("14: pipeline `flag` da Ação aplicar-flags (Desligar/Reaplicar) chama o controle, confirma ou falha a Ação e avisa a Entrega")]
        [InlineData("success", true, EstadoAcaoBot.Confirmada)]
        [InlineData("failed", false, EstadoAcaoBot.Falhou)]
        public async Task PipelineDeAplicarFlags(string status, bool sucesso, EstadoAcaoBot esperado)
        {
            var flag = Id(AcaoBotEntity.CriarDeFluxo(7, ProjetoId, 30, TipoAcaoBot.AplicarFlags, AmbienteDeploy.Producao, 0, 3, T0, "B3").Value, 2);
            flag.Iniciar(T0);
            flag.RegistrarPipeline(9701);
            _acoes.ObterPorPipelineAsync(ProjetoId, 9701, TipoAcaoBot.AplicarFlags, Arg.Any<CancellationToken>()).Returns(flag);
            _acoes.ObterPorPublicIdAsync(flag.PublicId, Arg.Any<CancellationToken>()).Returns(flag);
            var corpo = $$$"""{"object_attributes":{"id":9701,"status":"{{{status}}}","ref":"fluxo/x","sha":"abc","finished_at":"2026-12-01 11:00:00 UTC"},"project":{"path_with_namespace":"{{{Caminho}}}"}}""";

            (await Tratador().TratarAsync("Pipeline Hook", corpo, Ct)).IsSuccess.Should().BeTrue();

            await _controle.Received(1).AoFimDaPipelineAsync(flag, sucesso, Arg.Any<CancellationToken>());
            flag.Estado.Should().Be(esperado);
            await _eventos.Received(1).PublicarAsync(Arg.Is<EntregaAtualizada>(e => e.EntregaId == _entrega.PublicId), Arg.Any<CancellationToken>());
        }

        [Theory, DisplayName("11: pipeline ainda rodando não conclui nada")]
        [InlineData("running")]
        [InlineData("pending")]
        public async Task EmAndamento(string status)
        {
            await Tratar(status);

            await _controle.DidNotReceiveWithAnyArgs().AoFimDaPipelineAsync(default!, default, default);
            _acao.Estado.Should().Be(EstadoAcaoBot.Executando);
        }

        [Fact, DisplayName("11: reentrega do webhook (Ação já confirmada) não chama o controle nem grava de novo")]
        public async Task Reentrega()
        {
            _acao.Confirmar(T0.AddMinutes(10)).IsSuccess.Should().BeTrue();

            await Tratar("success");

            await _controle.DidNotReceiveWithAnyArgs().AoFimDaPipelineAsync(default!, default, default);
            await _uow.DidNotReceive().SaveChangesAsync();
        }

        [Fact, DisplayName("11: com Features:E7 desligada o webhook não trata a pipeline de liberacao")]
        public async Task SemE7()
        {
            _opcoesOrq.E7Ligada.Returns(false);

            await Tratar("success");

            await _controle.DidNotReceiveWithAnyArgs().AoFimDaPipelineAsync(default!, default, default);
            _acao.Estado.Should().Be(EstadoAcaoBot.Executando);
        }

        [Fact, DisplayName("11: corrida com outro webhook (conflito ao gravar) descarta o rastreio e responde sem erro")]
        public async Task Corrida()
        {
            _uow.SaveChangesAsync().Returns<Task<int>>(_ => throw new ConcorrenciaOtimistaException());

            await Tratar("success");

            _uow.Received(1).DescartarRastreamento();
        }

        private AcaoBotEntity NovaAcaoExecutando()
        {
            var a = Id(AcaoBotEntity.CriarDeFluxo(7, ProjetoId, 30, TipoAcaoBot.Liberar, AmbienteDeploy.Producao, 0, 3, T0, "B3").Value, 1);
            a.Iniciar(T0);
            a.RegistrarPipeline(PipelineLiberacao);
            return a;
        }

        [Fact, DisplayName("E7.3 review R3: unicidade de outra gravação (ler-flags) com a Ação ainda executando não é vencedor: 503 para o GitLab reentregar")]
        public async Task UnicidadeSemVencedorPedeReentrega()
        {
            _uow.SaveChangesAsync().Returns<Task<int>>(_ => throw new ViolacaoDeUnicidadeException("ix_acao_bot_chave"));
            _acoes.ObterPorPipelineAsync(ProjetoId, PipelineLiberacao, TipoAcaoBot.Liberar, Arg.Any<CancellationToken>()).Returns(_acao, NovaAcaoExecutando());

            var r = await Tratador().TratarAsync("Pipeline Hook", Corpo("success"), Ct);

            r.IsSuccess.Should().BeFalse();
            r.Errors[0].Type.Should().Be(TipoErro.Unavailable);
            _uow.Received().DescartarRastreamento();
        }

        [Fact, DisplayName("E7.3 review R3: unicidade com a Ação já concluída pelo outro webhook (vencedor) responde sem erro")]
        public async Task UnicidadeComVencedorResponde()
        {
            _uow.SaveChangesAsync().Returns<Task<int>>(_ => throw new ViolacaoDeUnicidadeException("ix_acao_bot_chave"));
            var vencedora = NovaAcaoExecutando();
            vencedora.Confirmar(T0.AddMinutes(10));
            _acoes.ObterPorPipelineAsync(ProjetoId, PipelineLiberacao, TipoAcaoBot.Liberar, Arg.Any<CancellationToken>()).Returns(_acao, vencedora);

            await Tratar("success");
        }

        [Fact, DisplayName("E7.3 review B1: falha inesperada ao concluir a liberação descarta o rastreio e o webhook responde 503 (o GitLab reentrega)")]
        public async Task FalhaInesperadaPedeReentrega()
        {
            _uow.SaveChangesAsync().Returns<Task<int>>(_ => throw new InvalidOperationException("banco fora"));

            var r = await Tratador().TratarAsync("Pipeline Hook", Corpo("success"), Ct);

            r.IsSuccess.Should().BeFalse();
            r.Errors[0].Type.Should().Be(TipoErro.Unavailable);
            _uow.Received().DescartarRastreamento();
        }

        [Fact, DisplayName("11: recusa do controle não confirma a Ação nem grava")]
        public async Task RecusaDoControle()
        {
            _controle.AoFimDaPipelineAsync(Arg.Any<AcaoBotEntity>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
                .Returns(Result.Falha(new Erro("flag.transicao-invalida", "x", TipoErro.Conflict)));

            await Tratar("success");

            _acao.Estado.Should().Be(EstadoAcaoBot.Executando);
            await _uow.DidNotReceive().SaveChangesAsync();
        }
    }
}
