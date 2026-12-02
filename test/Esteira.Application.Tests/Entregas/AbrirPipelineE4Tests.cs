using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Entregas.Orquestracao;
using Esteira.Application.Entregas.Pipeline;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using Esteira.Application.Interfaces.UnitOfWork;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Esteira.Application.Tests.Entregas
{
    // E4.4 (critérios 11, 13, 16 e 17): o `esteira-abrir` com a orquestração do Fluxo: Superado no qa, feature_flags, promoção
    // idempotente / Fluxo superado e as linhas de Deploy por Destino. Portas substituídas.
    [Trait("Fatia", "E4")]
    public class AbrirPipelineE4Tests
    {
        private const string Caminho = "grupo/api";
        private const string Sha = "0123456789abcdef0123456789abcdef01234567";
        private static readonly DateTime T0 = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private readonly IProjetoPorCaminhoQuery _porCaminho = Substitute.For<IProjetoPorCaminhoQuery>();
        private readonly IEntregaRepositorio _entregas = Substitute.For<IEntregaRepositorio>();
        private readonly IProjetoRepositorio _projetos = Substitute.For<IProjetoRepositorio>();
        private readonly IOcupacaoAmbienteRepositorio _ocupacoes = Substitute.For<IOcupacaoAmbienteRepositorio>();
        private readonly IDestinosDaPipelineQuery _destinos = Substitute.For<IDestinosDaPipelineQuery>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
        private readonly ITetoCustoDaAplicacaoQuery _teto = Substitute.For<ITetoCustoDaAplicacaoQuery>();
        private readonly Esteira.Application.Aplicacoes.IOpcoesDosAgentes _opcoesAgentes = Substitute.For<Esteira.Application.Aplicacoes.IOpcoesDosAgentes>();
        private readonly IOrquestradorDoFluxo _orquestrador = Substitute.For<IOrquestradorDoFluxo>();
        private readonly IDeployRepositorio _deploys = Substitute.For<IDeployRepositorio>();
        private readonly List<DeployEntity> _adicionados = [];
        private readonly EntregaEntity _entrega;
        private readonly FluxoEntity _fluxo;

        public AbrirPipelineE4Tests()
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, 7);
            var pessoa = Id(PessoaEntity.Criar("sub-1", "Fulano", "f@x.com", T0), 3);
            var projeto = Id(ProjetoEntity.Criar(7, 101, Caminho, "api", Stack.Dotnet), 10);
            _entrega = Id(EntregaEntity.Abrir(aplicacao, pessoa,
                [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B3", true), new FatiaDaEntrega("B2", true), new FatiaDaEntrega("B4", false)])], T0).Value, 20);
            _fluxo = Id(_entrega.Fluxos[0], 30);
            foreach (var (etapa, i) in _fluxo.Etapas.Select((e, i) => (e, i)))
                Id(etapa, 300 + i);

            _porCaminho.ObterIdAtivoAsync(Caminho, Arg.Any<CancellationToken>()).Returns(10L);
            _entregas.ObterPorPublicIdAsync(_entrega.PublicId, Arg.Any<CancellationToken>()).Returns(_entrega);
            foreach (var a in new[] { AmbienteDeploy.Qa, AmbienteDeploy.Hml, AmbienteDeploy.Producao })
                _projetos.ObterAmbienteAsync(10, a, Arg.Any<CancellationToken>()).Returns(AmbienteProjetoEntity.Criar(10, a, true).Value);
            _ocupacoes.ReservarAsync(default, default, default, default, default).ReturnsForAnyArgs(Result.Sucesso());
            _destinos.ListarAsync(default, default, default).ReturnsForAnyArgs(Task.FromResult<IReadOnlyList<DestinoNaResposta>>([]));
            _orquestrador.Ativo.Returns(true);
            _orquestrador.AoSuperarAsync(default!, default!, default).ReturnsForAnyArgs(Result.Sucesso());
            _deploys.AdicionarAsync(Arg.Do<DeployEntity>(d => _adicionados.Add(d)), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private AbrirPipelineHandler Handler() => new(_porCaminho, _entregas, _projetos, _ocupacoes, _destinos, _uow, new Relogio(), _teto, _opcoesAgentes,
            orquestrador: _orquestrador, deploys: _deploys);

        private AbrirPipelineEntrada Entrada(string process = "fluxo", string env = "qa", string? atalhoPor = null, string? atalhoMotivo = null)
            => new(process, env, _entrega.PublicId, _fluxo.PublicId, Sha, Caminho, "1", null, atalhoPor, atalhoMotivo, false);

        private static void Recusou(Result<AbrirPipelineResposta> r, string codigo, TipoErro tipo)
        {
            r.IsSuccess.Should().BeFalse();
            r.Errors.Should().ContainSingle().Which.Should().Match<Erro>(e => e.Code == codigo && e.Type == tipo);
        }

        [Fact, DisplayName("11: fluxo em qa chama AoSuperarAsync com a Aplicação e quem abriu a Entrega, antes de gravar")]
        public async Task FluxoQa_ChamaAoSuperar()
        {
            var r = await Handler().ExecutarAsync(Entrada(), Ct);

            r.IsSuccess.Should().BeTrue();
            Received.InOrder(() =>
            {
                _orquestrador.AoSuperarAsync(new ContextoDaOrquestracao(_entrega.AplicacaoId, _entrega.AbertaPorPessoaId, Esteira.Domain.Aplicacoes.OrigemAuditoria.Pipeline), _fluxo, Arg.Any<CancellationToken>());
                _uow.SaveChangesAsync();
            });
        }

        [Fact, DisplayName("11: AoSuperarAsync que recusa devolve o erro e não grava")]
        public async Task AoSuperarFalha_Recusa()
        {
            _orquestrador.AoSuperarAsync(default!, default!, default)
                .ReturnsForAnyArgs(Result.Falha(new Erro("fluxo.superado-por-si", "x", TipoErro.Validation)));

            var r = await Handler().ExecutarAsync(Entrada(), Ct);

            Recusou(r, "fluxo.superado-por-si", TipoErro.Validation);
            await _uow.DidNotReceive().SaveChangesAsync();
        }

        [Fact, DisplayName("19: o Superado do qa roda numa transação: abre antes do AoSuperarAsync e comita depois do SaveChanges")]
        public async Task AoSuperar_EmTransacao()
        {
            var r = await Handler().ExecutarAsync(Entrada(), Ct);

            r.IsSuccess.Should().BeTrue();
            Received.InOrder(() =>
            {
                _uow.BeginTransactionAsync();
                _orquestrador.AoSuperarAsync(Arg.Any<ContextoDaOrquestracao>(), _fluxo, Arg.Any<CancellationToken>());
                _uow.SaveChangesAsync();
                _uow.CommitAsync();
            });
            await _uow.DidNotReceive().RollbackAsync();
        }

        [Fact, DisplayName("19: AoSuperarAsync que recusa desfaz a transação")]
        public async Task AoSuperarFalha_Rollback()
        {
            _orquestrador.AoSuperarAsync(default!, default!, default)
                .ReturnsForAnyArgs(Result.Falha(new Erro("fluxo.superado-por-si", "x", TipoErro.Validation)));

            await Handler().ExecutarAsync(Entrada(), Ct);

            await _uow.Received(1).RollbackAsync();
            await _uow.DidNotReceive().CommitAsync();
        }

        [Fact, DisplayName("19: corrida de concorrência otimista dentro do AoSuperarAsync vira 409 pipeline.conflito-de-gravacao (nunca exceção) e desfaz a transação")]
        public async Task AoSuperar_Concorrencia_Conflito()
        {
            _orquestrador.AoSuperarAsync(default!, default!, default).ThrowsAsyncForAnyArgs(new ConcorrenciaOtimistaException());

            var r = await Handler().ExecutarAsync(Entrada(), Ct);

            Recusou(r, "pipeline.conflito-de-gravacao", TipoErro.Conflict);
            await _uow.Received(1).RollbackAsync();
            await _uow.DidNotReceive().CommitAsync();
        }

        [Fact, DisplayName("19: violação de unicidade dentro do AoSuperarAsync vira 409 pipeline.conflito-de-gravacao e desfaz a transação")]
        public async Task AoSuperar_Unicidade_Conflito()
        {
            _orquestrador.AoSuperarAsync(default!, default!, default).ThrowsAsyncForAnyArgs(new ViolacaoDeUnicidadeException("ix"));

            var r = await Handler().ExecutarAsync(Entrada(), Ct);

            Recusou(r, "pipeline.conflito-de-gravacao", TipoErro.Conflict);
            await _uow.Received(1).RollbackAsync();
        }

        [Theory, DisplayName("11: só o fluxo em qa supera; fluxo em production e promocao não chamam AoSuperarAsync")]
        [InlineData("fluxo", "production")]
        [InlineData("promocao", "hml")]
        public async Task OutrosCaminhos_NaoSuperam(string process, string env)
        {
            if (process == "promocao")
                _fluxo.RegistrarSha(Sha);

            await Handler().ExecutarAsync(Entrada(process, env, "Chefe", "motivo"), Ct);

            await _orquestrador.DidNotReceiveWithAnyArgs().AoSuperarAsync(default!, default!, default);
        }

        [Fact, DisplayName("11: com Features:E4 desligada o esteira-abrir não supera nada")]
        public async Task Desligada_NaoSupera()
        {
            _orquestrador.Ativo.Returns(false);

            var r = await Handler().ExecutarAsync(Entrada(), Ct);

            r.IsSuccess.Should().BeTrue();
            await _orquestrador.DidNotReceiveWithAnyArgs().AoSuperarAsync(default!, default!, default);
        }

        [Fact, DisplayName("13: feature_flags do qa lista só as Fatias com flag do Fluxo corrente (ausente = desligado)")]
        public async Task FeatureFlags_SoDoFluxoCorrente()
        {
            var r = await Handler().ExecutarAsync(Entrada(), Ct);

            r.Value.FeatureFlags.Should().Be("B2=true,B3=true");
        }

        [Theory, DisplayName("16: Fluxo superado recebe 409 pipeline.fluxo-superado (fluxo e promocao) e nada é gravado")]
        [InlineData("fluxo", "qa")]
        [InlineData("promocao", "hml")]
        public async Task FluxoSuperado_Recusa(string process, string env)
        {
            _fluxo.RegistrarSha(Sha);
            _fluxo.Superar(99, T0).IsSuccess.Should().BeTrue();

            var r = await Handler().ExecutarAsync(Entrada(process, env), Ct);

            Recusou(r, "pipeline.fluxo-superado", TipoErro.Conflict);
            await _uow.DidNotReceive().SaveChangesAsync();
            await _ocupacoes.DidNotReceiveWithAnyArgs().ReservarAsync(default, default, default, default, default);
        }

        [Fact, DisplayName("E4 review r11: fluxo no qa com a Etapa qa pulada (Atalho) é 409 pipeline.etapa-pulada, fail-closed: sem Artefato, Etapa intacta e nada gravado; promocao no hml não é afetada")]
        public async Task QaPulada_Recusa()
        {
            _fluxo.Etapa(EtapaDoFluxo.Qa).Pular("Chefe", "incidente", T0).IsSuccess.Should().BeTrue();

            var r = await Handler().ExecutarAsync(Entrada(), Ct);

            Recusou(r, "pipeline.etapa-pulada", TipoErro.Conflict);
            _fluxo.Sha.Should().BeNull();
            _fluxo.Etapa(EtapaDoFluxo.Qa).Estado.Should().Be(EstadoEtapa.Pulada);
            await _uow.DidNotReceive().SaveChangesAsync();
            await _orquestrador.DidNotReceiveWithAnyArgs().AoSuperarAsync(default!, default!, default);
        }

        [Fact, DisplayName("16: Fluxo superado em Entrega já encerrada também responde pipeline.fluxo-superado")]
        public async Task FluxoSuperado_EntregaEncerrada()
        {
            _fluxo.Superar(99, T0).IsSuccess.Should().BeTrue();
            _entrega.EncerrarSeSuperada().Should().BeTrue();

            Recusou(await Handler().ExecutarAsync(Entrada(), Ct), "pipeline.fluxo-superado", TipoErro.Conflict);
        }

        [Fact, DisplayName("16: promocao para o Ambiente reservado pelo próprio Fluxo é aceita; reservado por outro mantém ambiente.ocupado")]
        public async Task Promocao_ReservaPropriaEOutra()
        {
            _fluxo.RegistrarSha(Sha);
            (await Handler().ExecutarAsync(Entrada("promocao", "hml"), Ct)).IsSuccess.Should().BeTrue();
            await _ocupacoes.Received(1).ReservarAsync(10, AmbienteDeploy.Hml, 30, Arg.Any<DateTime>(), Arg.Any<CancellationToken>());

            _ocupacoes.ReservarAsync(default, default, default, default, default).ReturnsForAnyArgs(Result.Falha(OcupacaoAmbienteEntity.Ocupado()));
            Recusou(await Handler().ExecutarAsync(Entrada("promocao", "hml"), Ct), "ambiente.ocupado", TipoErro.Conflict);
        }

        [Fact, DisplayName("17: o esteira-abrir cria uma linha de Deploy por Destino da Etapa do Ambiente")]
        public async Task CriaUmDeployPorDestino()
        {
            _destinos.ListarAsync(10, AmbienteDeploy.Qa, Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<DestinoNaResposta>>(
                [new("local", 1, new Dictionary<string, string>()), new("aws", 2, new Dictionary<string, string>())]));

            var r = await Handler().ExecutarAsync(Entrada(), Ct);

            r.IsSuccess.Should().BeTrue();
            var qa = _fluxo.Etapa(EtapaDoFluxo.Qa);
            _adicionados.Select(d => (d.EtapaFluxoId, d.Destino, d.Ordem, d.Estado))
                .Should().BeEquivalentTo([(qa.Id, "local", 1, EstadoDeploy.Executando), (qa.Id, "aws", 2, EstadoDeploy.Executando)]);
            Received.InOrder(() =>
            {
                _deploys.AdicionarAsync(Arg.Any<DeployEntity>(), Arg.Any<CancellationToken>());
                _deploys.AdicionarAsync(Arg.Any<DeployEntity>(), Arg.Any<CancellationToken>());
                _uow.SaveChangesAsync();
            });
        }

        [Fact, DisplayName("17: Deploy que já existe executando não duplica; o que já terminou volta a executando (nova pipeline)")]
        public async Task DeployExistente_NaoDuplica_Reinicia()
        {
            var qa = _fluxo.Etapa(EtapaDoFluxo.Qa);
            var executando = DeployEntity.Criar(qa.Id, "local", 1, T0.AddMinutes(-5)).Value;
            var falhou = DeployEntity.Criar(qa.Id, "aws", 2, T0.AddMinutes(-5)).Value;
            falhou.AplicarStatusDaPipeline("failed", 900, T0.AddMinutes(-4)).IsSuccess.Should().BeTrue();
            _deploys.ObterAsync(qa.Id, "local", Arg.Any<CancellationToken>()).Returns(executando);
            _deploys.ObterAsync(qa.Id, "aws", Arg.Any<CancellationToken>()).Returns(falhou);
            _destinos.ListarAsync(10, AmbienteDeploy.Qa, Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<DestinoNaResposta>>(
                [new("local", 1, new Dictionary<string, string>()), new("aws", 2, new Dictionary<string, string>())]));

            (await Handler().ExecutarAsync(Entrada(), Ct)).IsSuccess.Should().BeTrue();

            _adicionados.Should().BeEmpty();
            executando.Estado.Should().Be(EstadoDeploy.Executando);
            falhou.Estado.Should().Be(EstadoDeploy.Executando);
        }

        [Fact, DisplayName("E4 review r2: replay do mesmo esteira-abrir (mesmo pipeline_id da Etapa) não volta Deploy concluido para executando")]
        public async Task Replay_NaoReiniciaDeployConcluido()
        {
            var qa = _fluxo.Etapa(EtapaDoFluxo.Qa);
            qa.IniciarExecucao(1, T0.AddMinutes(-6)).IsSuccess.Should().BeTrue();
            var concluido = DeployEntity.Criar(qa.Id, "local", 1, T0.AddMinutes(-5)).Value;
            concluido.AplicarStatusDaPipeline("success", 900, T0.AddMinutes(-4)).IsSuccess.Should().BeTrue();
            _deploys.ObterAsync(qa.Id, "local", Arg.Any<CancellationToken>()).Returns(concluido);
            _destinos.ListarAsync(10, AmbienteDeploy.Qa, Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<DestinoNaResposta>>(
                [new("local", 1, new Dictionary<string, string>())]));

            (await Handler().ExecutarAsync(Entrada(), Ct)).IsSuccess.Should().BeTrue();

            concluido.Estado.Should().Be(EstadoDeploy.Concluido);
        }

        [Fact, DisplayName("17: fluxo em production usa a Etapa prd para os Deploys")]
        public async Task Producao_UsaEtapaPrd()
        {
            _destinos.ListarAsync(10, AmbienteDeploy.Producao, Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<DestinoNaResposta>>(
                [new("local", 1, new Dictionary<string, string>())]));

            await Handler().ExecutarAsync(Entrada("fluxo", "production", "Chefe", "motivo"), Ct);

            _adicionados.Should().ContainSingle().Which.EtapaFluxoId.Should().Be(_fluxo.Etapa(EtapaDoFluxo.Prd).Id);
        }

        [Fact, DisplayName("17: com Features:E4 desligada nenhum Deploy é criado")]
        public async Task Desligada_SemDeploys()
        {
            _orquestrador.Ativo.Returns(false);
            _destinos.ListarAsync(10, AmbienteDeploy.Qa, Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<DestinoNaResposta>>(
                [new("local", 1, new Dictionary<string, string>())]));

            await Handler().ExecutarAsync(Entrada(), Ct);

            _adicionados.Should().BeEmpty();
        }

        private sealed class Relogio : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => new(T0);
        }
    }
}
