using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Pipeline;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Fatias;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas
{
    // E6.4 (critério 12): o `esteira-abrir` aceita `rollback` (production) do Fluxo revertido com a Ação `reverter` executando e o `sha` igual ao
    // ShaAlvo; devolve os Destinos de produção e o feature_flags completo do Projeto vindo do banco; nunca grava. Portas substituídas.
    [Trait("Fatia", "E6")]
    public class AbrirPipelineRollbackE6Tests
    {
        private const string Caminho = "grupo/api";
        private const string ShaRevertido = "0123456789abcdef0123456789abcdef01234567";
        private const string ShaAlvo = "fedcba9876543210fedcba9876543210fedcba98";
        private static readonly DateTime T0 = new(2026, 12, 18, 10, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private readonly IProjetoPorCaminhoQuery _porCaminho = Substitute.For<IProjetoPorCaminhoQuery>();
        private readonly IEntregaRepositorio _entregas = Substitute.For<IEntregaRepositorio>();
        private readonly IProjetoRepositorio _projetos = Substitute.For<IProjetoRepositorio>();
        private readonly IOcupacaoAmbienteRepositorio _ocupacoes = Substitute.For<IOcupacaoAmbienteRepositorio>();
        private readonly IDestinosDaPipelineQuery _destinos = Substitute.For<IDestinosDaPipelineQuery>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
        private readonly ITetoCustoDaAplicacaoQuery _teto = Substitute.For<ITetoCustoDaAplicacaoQuery>();
        private readonly Esteira.Application.Aplicacoes.IOpcoesDosAgentes _agentes = Substitute.For<Esteira.Application.Aplicacoes.IOpcoesDosAgentes>();
        private readonly IOpcoesDaOrquestracao _opcoes = Substitute.For<IOpcoesDaOrquestracao>();
        private readonly ILiberacaoRepositorio _liberacoes = Substitute.For<ILiberacaoRepositorio>();
        private readonly IAcaoBotRepositorio _acoes = Substitute.For<IAcaoBotRepositorio>();
        private readonly EntregaEntity _entrega;
        private readonly FluxoEntity _fluxo;

        public AbrirPipelineRollbackE6Tests()
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, 7);
            var pessoa = Id(PessoaEntity.Criar("sub-1", "Fulano", "f@x.com", T0), 3);
            var projeto = Id(ProjetoEntity.Criar(7, 101, Caminho, "api", Stack.Dotnet), 10);
            _entrega = Id(EntregaEntity.Abrir(aplicacao, pessoa,
                [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B3", true), new FatiaDaEntrega("B4", true)])], T0).Value, 20);
            _fluxo = Id(_entrega.Fluxos[0], 30);
            _fluxo.RegistrarSha(ShaRevertido);
            _fluxo.Etapa(EtapaDoFluxo.Prd).IniciarExecucao(1, T0).IsSuccess.Should().BeTrue();
            _fluxo.Etapa(EtapaDoFluxo.Prd).AplicarStatusDaPipeline("success", T0.AddMinutes(1)).IsSuccess.Should().BeTrue();
            _fluxo.RegistrarReversao(500, T0.AddMinutes(5)).IsSuccess.Should().BeTrue();

            _opcoes.E7Ligada.Returns(true);
            _opcoes.E6Ligada.Returns(true);
            _porCaminho.ObterIdAtivoAsync(Caminho, Arg.Any<CancellationToken>()).Returns(10L);
            _entregas.ObterPorPublicIdAsync(_entrega.PublicId, Arg.Any<CancellationToken>()).Returns(_entrega);
            _projetos.ObterAmbienteAsync(10, AmbienteDeploy.Producao, Arg.Any<CancellationToken>())
                .Returns(AmbienteProjetoEntity.Criar(10, AmbienteDeploy.Producao, true).Value);
            _destinos.ListarAsync(10, AmbienteDeploy.Producao, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlyList<DestinoNaResposta>>([new DestinoNaResposta("k8s", 1, new Dictionary<string, string>())]));
            // O rollback desligou o flag da Fatia B3 (banco); B1 é de uma Entrega anterior e segue ligada.
            _liberacoes.ListarFlagsDeProducaoAsync(10, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlyList<FlagDeProducao>>([new FlagDeProducao("B1", true), new FlagDeProducao("B3", false)]));
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private void AcaoExecutando(TipoAcaoBot tipo = TipoAcaoBot.Reverter)
        {
            var acao = Id(AcaoBotEntity.CriarDeFluxo(7, 10, 30, tipo, AmbienteDeploy.Producao, 1, 3, T0, "motivo do rollback", shaAlvo: ShaAlvo).Value, 600);
            acao.Iniciar(T0).IsSuccess.Should().BeTrue();
            _acoes.ObterEmExecucaoDoFluxoAsync(30, tipo, Arg.Any<CancellationToken>()).Returns(acao);
        }

        private AbrirPipelineHandler Handler() => new(_porCaminho, _entregas, _projetos, _ocupacoes, _destinos, _uow, TimeProvider.System, _teto, _agentes,
            opcoesDaOrquestracao: _opcoes, liberacoes: _liberacoes, acoes: _acoes);

        private AbrirPipelineEntrada Entrada(string sha = ShaAlvo, string env = "production")
            => new("rollback", env, _entrega.PublicId, _fluxo.PublicId, sha, Caminho, "1", null, null, null, false);

        [Fact, DisplayName("12: rollback com a Ação reverter executando e o sha igual ao ShaAlvo é aceito: Destinos de produção e feature_flags completo do banco, sem gravar")]
        public async Task Aceita()
        {
            AcaoExecutando();

            var r = await Handler().ExecutarAsync(Entrada(), Ct);

            r.IsSuccess.Should().BeTrue();
            r.Value.FeatureFlags.Should().Be("B1=true,B3=false,B4=false", "o estado completo do Projeto: Fatia de Entrega anterior segue ligada, a revertida desligada");
            r.Value.Destinos.Should().ContainSingle().Which.Nome.Should().Be("k8s");
            await _uow.DidNotReceiveWithAnyArgs().SaveChangesAsync();
            await _ocupacoes.DidNotReceiveWithAnyArgs().ReservarAsync(default, default, default, default, default);
        }

        [Fact, DisplayName("12: sem a Ação reverter executando, pipeline.sem-acao-de-rollback")]
        public async Task SemAcao()
        {
            var r = await Handler().ExecutarAsync(Entrada(), Ct);

            r.IsSuccess.Should().BeFalse();
            r.Errors[0].Code.Should().Be("pipeline.sem-acao-de-rollback");
        }

        [Fact, DisplayName("12: a Ação de outro tipo não vale: rollback só aceita a Ação reverter")]
        public async Task AcaoDeOutroTipo()
        {
            AcaoExecutando(TipoAcaoBot.AplicarFlags);

            var r = await Handler().ExecutarAsync(Entrada(), Ct);

            r.Errors[0].Code.Should().Be("pipeline.sem-acao-de-rollback");
        }

        [Theory, DisplayName("12: sha diferente do ShaAlvo da Ação (inclusive o do próprio Fluxo revertido), pipeline.sha-diferente")]
        [InlineData(ShaRevertido)]
        [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
        public async Task ShaDiferente(string sha)
        {
            AcaoExecutando();

            var r = await Handler().ExecutarAsync(Entrada(sha), Ct);

            r.Errors[0].Code.Should().Be("pipeline.sha-diferente");
        }

        [Fact, DisplayName("12: com a flag desligada (sem Features:E6, com E7), rollback é recusado como na E7 (pipeline.processo-nao-suportado)")]
        public async Task FlagDesligadaRecusa()
        {
            _opcoes.E6Ligada.Returns(false);
            AcaoExecutando();

            var r = await Handler().ExecutarAsync(Entrada(), Ct);

            r.Errors[0].Code.Should().Be("pipeline.processo-nao-suportado");
        }

        [Fact, DisplayName("12: rollback só existe em production: env hml é recusado")]
        public async Task SoProducao()
        {
            AcaoExecutando();

            var r = await Handler().ExecutarAsync(Entrada(env: "hml"), Ct);

            r.Errors[0].Code.Should().Be("pipeline.processo-nao-suportado");
        }

        [Fact, DisplayName("12: Fluxo de outro Projeto ou inexistente: pipeline.sem-entrega-aberta")]
        public async Task FluxoDeOutroProjeto()
        {
            AcaoExecutando();
            _porCaminho.ObterIdAtivoAsync(Caminho, Arg.Any<CancellationToken>()).Returns(99L);

            var r = await Handler().ExecutarAsync(Entrada(), Ct);

            r.Errors[0].Code.Should().Be("pipeline.sem-entrega-aberta");
        }
    }
}
