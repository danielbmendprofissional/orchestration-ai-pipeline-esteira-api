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
using NSubstitute.ExceptionExtensions;

namespace Esteira.Application.Tests.Eventos
{
    // E4.4 (critérios 10 e 17): o webhook da pipeline atualiza o Deploy do Destino (pipeline filha, `source_pipeline`) sem mexer na Etapa,
    // e a Etapa prd concluida libera a ocupação da produção. Portas falsas.
    [Trait("Fatia", "E4")]
    public class WebhookDeployE4Tests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const string Caminho = "valuto/api";
        private const long ProjetoId = 72;
        private const long PipelineMae = 9001;
        private const long PipelineFilha = 9100;
        private static readonly Guid AppPublicId = Guid.NewGuid();
        private static readonly DateTime T0 = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);

        private readonly IProjetoDoWebhookQuery _projetos = Substitute.For<IProjetoDoWebhookQuery>();
        private readonly IAcaoBotRepositorio _acoes = Substitute.For<IAcaoBotRepositorio>();
        private readonly IEntregaRepositorio _entregas = Substitute.For<IEntregaRepositorio>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
        private readonly IOpcoesDaEntrega _opcoes = Substitute.For<IOpcoesDaEntrega>();
        private readonly IPublicadorDeEventos _eventos = Substitute.For<IPublicadorDeEventos>();
        private readonly IOrquestradorDoFluxo _orquestrador = Substitute.For<IOrquestradorDoFluxo>();
        private readonly IDeployRepositorio _deploys = Substitute.For<IDeployRepositorio>();
        private readonly IConsultasDaOrquestracao _consultas = Substitute.For<IConsultasDaOrquestracao>();
        private readonly IOcupacaoAmbienteRepositorio _ocupacoes = Substitute.For<IOcupacaoAmbienteRepositorio>();
        private readonly List<string> _ordem = [];
        private readonly EntregaEntity _entrega;
        private readonly FluxoEntity _fluxo;

        public WebhookDeployE4Tests()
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
            _orquestrador.AoLiberarAsync(default!, default, default, default).ReturnsForAnyArgs(Result.Sucesso());
            _consultas.ObterAbertaPorDoFluxoAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns((long?)3);
            OcupanteDaProducao(30);
            _projetos.ObterAtivoAsync(Caminho, Arg.Any<CancellationToken>())
                .Returns(new ProjetoDoWebhook(ProjetoId, Guid.NewGuid(), 7, AppPublicId));
            _acoes.ListarEmExecucaoPorTipoAsync(Arg.Any<TipoAcaoBot>(), Arg.Any<CancellationToken>()).Returns([]);
            _uow.SaveChangesAsync().Returns(_ => { _ordem.Add("commit"); return Task.FromResult(1); });
            _orquestrador.AoLiberarAsync(default!, default, default, default).ReturnsForAnyArgs(_ => { _ordem.Add("liberar"); return Task.FromResult(Result.Sucesso()); });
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
                orquestrador: _orquestrador, deploys: _deploys, consultas: _consultas, ocupacoes: _ocupacoes);
        }

        private void EtapaExecutando(EtapaDoFluxo etapa)
        {
            _fluxo.Etapa(etapa).IniciarExecucao(PipelineMae, T0.AddMinutes(1)).IsSuccess.Should().BeTrue();
            _entregas.ObterEtapaPorPipelineAsync(ProjetoId, PipelineMae, Arg.Any<CancellationToken>()).Returns(c =>
                Task.FromResult<EtapaDaPipeline?>(new EtapaDaPipeline(_fluxo.Etapa(etapa), _fluxo.PublicId, _entrega.PublicId)));
        }

        private static string Corpo(string status, long id = PipelineMae)
            => $$$"""{"object_attributes":{"id":{{{id}}},"status":"{{{status}}}","ref":"fluxo","sha":"abc","finished_at":"2026-12-01 11:00:00 UTC"},"project":{"path_with_namespace":"{{{Caminho}}}"}}""";

        private static string CorpoFilha(string status, string destino = "local", long mae = PipelineMae)
            => $$$"""{"object_attributes":{"id":{{{PipelineFilha}}},"status":"{{{status}}}","ref":"fluxo","sha":"abc","finished_at":"2026-12-01 11:00:00 UTC","variables":[{"key":"OUTRA","value":"x"},{"key":"DESTINO","value":"{{{destino}}}"}]},"source_pipeline":{"pipeline_id":{{{mae}}},"job_id":5},"project":{"path_with_namespace":"{{{Caminho}}}"}}""";

        private DeployEntity DeployExecutando(EtapaDoFluxo etapa, string destino = "local")
        {
            var d = DeployEntity.Criar(_fluxo.Etapa(etapa).Id, destino, 1, T0.AddMinutes(1)).Value;
            _deploys.ObterAsync(_fluxo.Etapa(etapa).Id, destino, Arg.Any<CancellationToken>()).Returns(d);
            return d;
        }

        [Theory, DisplayName("sem o webhook da filha, o fim da mãe encerra o Destino único")]
        [InlineData("success", EstadoDeploy.Concluido)]
        [InlineData("failed", EstadoDeploy.Falhou)]
        public async Task FimDaMae_EncerraODestinoUnico(string status, EstadoDeploy esperado)
        {
            EtapaExecutando(EtapaDoFluxo.Qa);
            var deploy = DeployExecutando(EtapaDoFluxo.Qa);
            _deploys.ListarDaEtapaAsync(_fluxo.Etapa(EtapaDoFluxo.Qa).Id, Arg.Any<CancellationToken>()).Returns([deploy]);

            (await Tratador().TratarAsync("Pipeline Hook", Corpo(status), Ct)).IsSuccess.Should().BeTrue();

            deploy.Estado.Should().Be(esperado);
        }

        [Fact, DisplayName("mãe que falha com vários Destinos não diz qual falhou: ficam como estão")]
        public async Task MaeFalhou_ComVariosDestinos_NaoEncerra()
        {
            EtapaExecutando(EtapaDoFluxo.Qa);
            var um = DeployExecutando(EtapaDoFluxo.Qa);
            var outro = DeployExecutando(EtapaDoFluxo.Qa, "outro");
            _deploys.ListarDaEtapaAsync(_fluxo.Etapa(EtapaDoFluxo.Qa).Id, Arg.Any<CancellationToken>()).Returns([um, outro]);

            (await Tratador().TratarAsync("Pipeline Hook", Corpo("failed"), Ct)).IsSuccess.Should().BeTrue();

            new[] { um.Estado, outro.Estado }.Should().AllBeEquivalentTo(EstadoDeploy.Executando);
        }

        [Trait("Fatia", "X8")]
        [Fact, DisplayName("10: Etapa prd que fica concluida chama AoLiberarAsync(producao) com o Projeto e quem abriu a Entrega, antes do commit")]
        public async Task PrdConcluida_Libera()
        {
            EtapaExecutando(EtapaDoFluxo.Prd);

            (await Tratador().TratarAsync("Pipeline Hook", Corpo("success"), Ct)).IsSuccess.Should().BeTrue();

            _fluxo.Etapa(EtapaDoFluxo.Prd).Estado.Should().Be(EstadoEtapa.Concluido);
            // X8: o webhook diz qual Fluxo espera soltar.
            await _orquestrador.Received(1).AoLiberarAsync(new ContextoDaOrquestracao(7, 3, Esteira.Domain.Aplicacoes.OrigemAuditoria.Pipeline) { SomenteDoFluxo = _fluxo.Etapa(EtapaDoFluxo.Prd).FluxoId }, ProjetoId, AmbienteDeploy.Producao, Arg.Any<CancellationToken>());
            _ordem.Should().Equal("liberar", "commit");
        }
        private void OcupanteDaProducao(long? fluxoId)
            => _ocupacoes.ObterAsync(ProjetoId, AmbienteDeploy.Producao, Arg.Any<CancellationToken>()).Returns(
                fluxoId is { } id ? OcupacaoAmbienteEntity.Reservar(null, ProjetoId, AmbienteDeploy.Producao, id, T0).Value : null);

        [Fact, DisplayName("E4 review: prd concluida só libera a produção se o ocupante atual é o Fluxo da Etapa (outro ocupante ou ninguém: não chama AoLiberarAsync)")]
        public async Task PrdConcluida_SoLiberaSeForOOcupante()
        {
            OcupanteDaProducao(99);
            EtapaExecutando(EtapaDoFluxo.Prd);

            (await Tratador().TratarAsync("Pipeline Hook", Corpo("success"), Ct)).IsSuccess.Should().BeTrue();

            _fluxo.Etapa(EtapaDoFluxo.Prd).Estado.Should().Be(EstadoEtapa.Concluido);
            await _orquestrador.DidNotReceiveWithAnyArgs().AoLiberarAsync(default!, default, default, default);
            await _uow.DidNotReceive().BeginTransactionAsync();
        }

        [Fact, DisplayName("E4 review: a liberação da produção roda numa transação: abre antes do AoLiberarAsync e comita depois do SaveChanges")]
        public async Task PrdConcluida_Libera_EmTransacao()
        {
            EtapaExecutando(EtapaDoFluxo.Prd);

            await Tratador().TratarAsync("Pipeline Hook", Corpo("success"), Ct);

            Received.InOrder(() =>
            {
                _uow.BeginTransactionAsync();
                _orquestrador.AoLiberarAsync(Arg.Any<ContextoDaOrquestracao>(), ProjetoId, AmbienteDeploy.Producao, Arg.Any<CancellationToken>());
                _uow.SaveChangesAsync();
                _uow.CommitAsync();
            });
            await _uow.DidNotReceive().RollbackAsync();
        }

        [Theory, DisplayName("E4 review: corrida (token/unicidade) dentro da liberação desfaz a transação e o webhook segue sem erro, sem commit")]
        [InlineData(true)]
        [InlineData(false)]
        public async Task PrdConcluida_CorridaNaLiberacao_RollbackSemDerrubar(bool concorrencia)
        {
            Exception ex = concorrencia ? new ConcorrenciaOtimistaException() : new ViolacaoDeUnicidadeException("ix");
            _orquestrador.AoLiberarAsync(default!, default, default, default).ThrowsAsyncForAnyArgs(ex);
            ReloadVoltaParaExecutando(_fluxo.Etapa(EtapaDoFluxo.Prd));
            EtapaExecutando(EtapaDoFluxo.Prd);

            (await Tratador().TratarAsync("Pipeline Hook", Corpo("success"), Ct)).IsSuccess.Should().BeTrue();

            await _uow.Received(2).RollbackAsync();
            _uow.Received(2).DescartarRastreamento();
            await _uow.DidNotReceive().CommitAsync();
        }


        // Simula o ChangeTracker.Clear + releitura do EF: depois do rollback a Etapa volta ao que está no banco (executando).
        private void ReloadVoltaParaExecutando(EtapaFluxoEntity etapa)
            => _uow.When(u => u.DescartarRastreamento()).Do(_ =>
                {
                    typeof(EtapaFluxoEntity).GetProperty(nameof(EtapaFluxoEntity.Estado))!.SetValue(etapa, EstadoEtapa.Executando);
                    typeof(EtapaFluxoEntity).GetProperty(nameof(EtapaFluxoEntity.UltimoEventoEm))!.SetValue(etapa, T0.AddMinutes(1));
                });

        [Trait("Fatia", "X8")]
        [Theory, DisplayName("E4 review r2: corrida/falha na liberação da prd faz rollback, recarrega a Etapa e ainda grava o concluido (sem commit de transação)")]
        [InlineData("falha")]
        [InlineData("concorrencia")]
        [InlineData("unicidade")]
        public async Task PrdConcluida_FalhaNaLiberacao_NaoPerdeOStatus(string tipo)
        {
            var etapa = _fluxo.Etapa(EtapaDoFluxo.Prd);
            ReloadVoltaParaExecutando(etapa);
            if (tipo == "falha")
                _orquestrador.AoLiberarAsync(default!, default, default, default).ReturnsForAnyArgs(Result.Falha(new Erro("ambiente.ocupado", "x", TipoErro.Conflict)));
            else
                _orquestrador.AoLiberarAsync(default!, default, default, default).ThrowsAsyncForAnyArgs(
                    tipo == "concorrencia" ? new ConcorrenciaOtimistaException() : new ViolacaoDeUnicidadeException("ix"));
            EtapaExecutando(EtapaDoFluxo.Prd);

            (await Tratador().TratarAsync("Pipeline Hook", Corpo("success"), Ct)).IsSuccess.Should().BeTrue();

            etapa.Estado.Should().Be(EstadoEtapa.Concluido);
            await _uow.Received(tipo == "falha" ? 1 : 2).RollbackAsync();
            _uow.Received(tipo == "falha" ? 1 : 2).DescartarRastreamento();
            await _uow.DidNotReceive().CommitAsync();
            await _uow.Received(1).SaveChangesAsync();
            await _eventos.Received(1).PublicarAsync(Arg.Any<EntregaAtualizada>(), Arg.Any<CancellationToken>());
        }
        [Fact, DisplayName("E4 review r4: corrida na liberação da prd tenta liberar de novo; na segunda dá certo e a ocupação é solta")]
        public async Task PrdConcluida_CorridaUmaVez_LiberaNaSegundaTentativa()
        {
            var etapa = _fluxo.Etapa(EtapaDoFluxo.Prd);
            ReloadVoltaParaExecutando(etapa);
            var chamadas = 0;
            _orquestrador.AoLiberarAsync(default!, default, default, default).ReturnsForAnyArgs(_ =>
                ++chamadas == 1 ? throw new ConcorrenciaOtimistaException() : Task.FromResult(Result.Sucesso()));
            EtapaExecutando(EtapaDoFluxo.Prd);

            (await Tratador().TratarAsync("Pipeline Hook", Corpo("success"), Ct)).IsSuccess.Should().BeTrue();

            chamadas.Should().Be(2);
            etapa.Estado.Should().Be(EstadoEtapa.Concluido);
            await _uow.Received(1).RollbackAsync();
            await _uow.Received(1).CommitAsync();
        }


        [Fact, DisplayName("E4 review r2: erro qualquer no SaveChanges da transação de liberação faz rollback")]
        public async Task PrdConcluida_ErroNoSave_FazRollback()
        {
            _uow.SaveChangesAsync().ThrowsAsync(new InvalidOperationException("boom"));
            EtapaExecutando(EtapaDoFluxo.Prd);

            await Tratador().TratarAsync("Pipeline Hook", Corpo("success"), Ct);

            await _uow.Received(1).RollbackAsync();
            await _uow.DidNotReceive().CommitAsync();
        }

        [Theory, DisplayName("10: prd failed, hml success e Features:E4 desligada não liberam nada")]
        [InlineData("prd", "failed", true)]
        [InlineData("hml", "success", true)]
        [InlineData("prd", "success", false)]
        public async Task OutrosCasos_NaoLiberam(string etapa, string status, bool ligada)
        {
            _orquestrador.Ativo.Returns(ligada);
            EtapaExecutando(etapa == "prd" ? EtapaDoFluxo.Prd : EtapaDoFluxo.Hml);

            await Tratador().TratarAsync("Pipeline Hook", Corpo(status), Ct);

            await _orquestrador.DidNotReceiveWithAnyArgs().AoLiberarAsync(default!, default, default, default);
        }

        [Theory, DisplayName("17: pipeline filha (source_pipeline) atualiza o Deploy do Destino e não muda o estado da Etapa")]
        [InlineData("success", EstadoDeploy.Concluido)]
        [InlineData("failed", EstadoDeploy.Falhou)]
        [InlineData("canceled", EstadoDeploy.Cancelado)]
        public async Task Filha_AtualizaODeploy_SemMexerNaEtapa(string status, EstadoDeploy esperado)
        {
            EtapaExecutando(EtapaDoFluxo.Prd);
            var deploy = DeployExecutando(EtapaDoFluxo.Prd);

            (await Tratador().TratarAsync("Pipeline Hook", CorpoFilha(status), Ct)).IsSuccess.Should().BeTrue();

            deploy.Estado.Should().Be(esperado);
            deploy.PipelineGitLabId.Should().Be(PipelineFilha);
            _fluxo.Etapa(EtapaDoFluxo.Prd).Estado.Should().Be(EstadoEtapa.Executando);
            await _orquestrador.DidNotReceiveWithAnyArgs().AoLiberarAsync(default!, default, default, default);
            await _uow.Received(1).SaveChangesAsync();
        }

        [Fact, DisplayName("17: pipeline filha de Destino sem linha de Deploy ou de pipeline mãe desconhecida é no-op (200, sem gravar)")]
        public async Task Filha_SemDeployOuSemMae_NoOp()
        {
            EtapaExecutando(EtapaDoFluxo.Prd);

            (await Tratador().TratarAsync("Pipeline Hook", CorpoFilha("success", destino: "inexistente"), Ct)).IsSuccess.Should().BeTrue();
            (await Tratador().TratarAsync("Pipeline Hook", CorpoFilha("success", mae: 1), Ct)).IsSuccess.Should().BeTrue();

            await _uow.DidNotReceive().SaveChangesAsync();
        }

        private static string ComOrigem(string corpo) => corpo.Replace(@",""project""", @",""source_pipeline"":{""pipeline_id"":5,""job_id"":1},""project""");

        [Theory, DisplayName("E4 review r5: pipeline guardada na Etapa que traz source_pipeline continua atualizando a Etapa com Features:E4 desligada, ou ligada sem Deploy do Destino")]
        [InlineData(false)]
        [InlineData(true)]
        public async Task PipelineDaEtapaComOrigem_SemDeploy_AtualizaAEtapa(bool e4Ligada)
        {
            _orquestrador.Ativo.Returns(e4Ligada);
            EtapaExecutando(EtapaDoFluxo.Hml);

            (await Tratador().TratarAsync("Pipeline Hook", ComOrigem(Corpo("success")), Ct)).IsSuccess.Should().BeTrue();

            _fluxo.Etapa(EtapaDoFluxo.Hml).Estado.Should().Be(EstadoEtapa.AguardandoAprovacao);
        }

        [Fact, DisplayName("17: com Features:E4 desligada a pipeline filha não toca o Deploy")]
        public async Task Filha_Desligada_NaoToca()
        {
            _orquestrador.Ativo.Returns(false);
            EtapaExecutando(EtapaDoFluxo.Prd);
            var deploy = DeployExecutando(EtapaDoFluxo.Prd);

            await Tratador().TratarAsync("Pipeline Hook", CorpoFilha("success"), Ct);

            deploy.Estado.Should().Be(EstadoDeploy.Executando);
            await _uow.DidNotReceive().SaveChangesAsync();
        }

        [Fact, DisplayName("17: evento da filha mais antigo que o último aplicado ao Deploy é descartado sem gravar")]
        public async Task Filha_EventoAntigo_Descartado()
        {
            EtapaExecutando(EtapaDoFluxo.Prd);
            var deploy = DeployExecutando(EtapaDoFluxo.Prd);
            deploy.Reiniciar(null, T0.AddDays(1));

            await Tratador().TratarAsync("Pipeline Hook", CorpoFilha("success"), Ct);

            deploy.Estado.Should().Be(EstadoDeploy.Executando);
            await _uow.DidNotReceive().SaveChangesAsync();
        }
    }
}
