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
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas.Liberacao
{
    // E7.3 (critério 10): o `esteira-abrir` aceita `liberacao` e `flag` com Features:E7 ligada, de Fluxo com a prd concluida, SHA igual ao do
    // Fluxo e a Ação correspondente executando; devolve o feature_flags completo de produção e não grava nada. Portas substituídas.
    [Trait("Fatia", "E7")]
    public class AbrirPipelineLiberacaoE7Tests
    {
        private const string Caminho = "grupo/api";
        private const string Sha = "0123456789abcdef0123456789abcdef01234567";
        private static readonly DateTime T0 = new(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc);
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

        public AbrirPipelineLiberacaoE7Tests()
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, 7);
            var pessoa = Id(PessoaEntity.Criar("sub-1", "Fulano", "f@x.com", T0), 3);
            var projeto = Id(ProjetoEntity.Criar(7, 101, Caminho, "api", Stack.Dotnet), 10);
            _entrega = Id(EntregaEntity.Abrir(aplicacao, pessoa,
                [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B3", true), new FatiaDaEntrega("B4", true)])], T0).Value, 20);
            _fluxo = Id(_entrega.Fluxos[0], 30);
            _fluxo.RegistrarSha(Sha);
            _fluxo.Etapa(EtapaDoFluxo.Prd).IniciarExecucao(1, T0).IsSuccess.Should().BeTrue();
            _fluxo.Etapa(EtapaDoFluxo.Prd).AplicarStatusDaPipeline("success", T0.AddMinutes(1)).IsSuccess.Should().BeTrue();

            _opcoes.E7Ligada.Returns(true);
            _porCaminho.ObterIdAtivoAsync(Caminho, Arg.Any<CancellationToken>()).Returns(10L);
            _entregas.ObterPorPublicIdAsync(_entrega.PublicId, Arg.Any<CancellationToken>()).Returns(_entrega);
            _projetos.ObterAmbienteAsync(10, AmbienteDeploy.Producao, Arg.Any<CancellationToken>())
                .Returns(AmbienteProjetoEntity.Criar(10, AmbienteDeploy.Producao, true).Value);
            _destinos.ListarAsync(default, default, default).ReturnsForAnyArgs(Task.FromResult<IReadOnlyList<DestinoNaResposta>>([]));
            _liberacoes.ListarFlagsDeProducaoAsync(10, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlyList<FlagDeProducao>>([new FlagDeProducao("B1", true), new FlagDeProducao("B3", true)]));
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private void AcaoExecutando(TipoAcaoBot tipo)
        {
            var acao = Id(AcaoBotEntity.CriarDeFluxo(7, 10, 30, tipo, AmbienteDeploy.Producao, 0, 3, T0).Value, 600);
            acao.Iniciar(T0).IsSuccess.Should().BeTrue();
            _acoes.ObterEmExecucaoDoFluxoAsync(30, tipo, Arg.Any<CancellationToken>()).Returns(acao);
        }

        private AbrirPipelineHandler Handler() => new(_porCaminho, _entregas, _projetos, _ocupacoes, _destinos, _uow, new Relogio(), _teto, _agentes,
            opcoesDaOrquestracao: _opcoes, liberacoes: _liberacoes, acoes: _acoes);

        private AbrirPipelineEntrada Entrada(string process, string sha = Sha, bool somenteLeitura = false)
            => new(process, "production", _entrega.PublicId, _fluxo.PublicId, sha, Caminho, "1", null, null, null, somenteLeitura);

        [Fact, DisplayName("10: liberacao com prd concluida, SHA igual e a Ação liberar executando é aceita e devolve o feature_flags completo, sem gravar")]
        public async Task LiberacaoAceita()
        {
            AcaoExecutando(TipoAcaoBot.Liberar);

            var r = await Handler().ExecutarAsync(Entrada("liberacao"), Ct);

            r.IsSuccess.Should().BeTrue();
            r.Value.FeatureFlags.Should().Be("B1=true,B3=true,B4=false");
            await _uow.DidNotReceiveWithAnyArgs().SaveChangesAsync();
            await _ocupacoes.DidNotReceiveWithAnyArgs().ReservarAsync(default, default, default, default, default);
        }

        [Fact, DisplayName("10: flag (aplicar) com a Ação aplicar-flags executando é aceito e devolve o feature_flags completo")]
        public async Task FlagAceito()
        {
            AcaoExecutando(TipoAcaoBot.AplicarFlags);

            var r = await Handler().ExecutarAsync(Entrada("flag"), Ct);

            r.IsSuccess.Should().BeTrue();
            r.Value.FeatureFlags.Should().Be("B1=true,B3=true,B4=false");
        }

        [Fact, DisplayName("10: flag de leitura (flag_somente_leitura) com a Ação ler-flags executando devolve o mesmo e não grava nada")]
        public async Task FlagDeLeituraAceito()
        {
            AcaoExecutando(TipoAcaoBot.LerFlags);

            var r = await Handler().ExecutarAsync(Entrada("flag", somenteLeitura: true), Ct);

            r.IsSuccess.Should().BeTrue();
            r.Value.FeatureFlags.Should().Be("B1=true,B3=true,B4=false");
            await _uow.DidNotReceiveWithAnyArgs().SaveChangesAsync();
        }

        [Theory, DisplayName("10: sem a Ação correspondente executando, pipeline.sem-acao-de-flag")]
        [InlineData("liberacao", false)]
        [InlineData("flag", false)]
        [InlineData("flag", true)]
        public async Task SemAcao(string process, bool leitura)
        {
            var r = await Handler().ExecutarAsync(Entrada(process, somenteLeitura: leitura), Ct);

            r.IsSuccess.Should().BeFalse();
            r.Errors[0].Code.Should().Be("pipeline.sem-acao-de-flag");
        }

        [Fact, DisplayName("10: a Ação de outro tipo não vale: liberacao só aceita a Ação liberar")]
        public async Task AcaoDeOutroTipo()
        {
            AcaoExecutando(TipoAcaoBot.AplicarFlags);

            var r = await Handler().ExecutarAsync(Entrada("liberacao"), Ct);

            r.Errors[0].Code.Should().Be("pipeline.sem-acao-de-flag");
        }

        [Fact, DisplayName("10: SHA diferente do Fluxo recusa com pipeline.sha-diferente")]
        public async Task ShaDiferente()
        {
            AcaoExecutando(TipoAcaoBot.Liberar);

            var r = await Handler().ExecutarAsync(Entrada("liberacao", sha: new string('a', 40)), Ct);

            r.Errors[0].Code.Should().Be("pipeline.sha-diferente");
        }

        [Fact, DisplayName("10: Fluxo com a prd ainda não concluida recusa com pipeline.producao-nao-concluida")]
        public async Task ProducaoNaoConcluida()
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, 7);
            var pessoa = Id(PessoaEntity.Criar("sub-1", "Fulano", "f@x.com", T0), 3);
            var projeto = Id(ProjetoEntity.Criar(7, 101, Caminho, "api", Stack.Dotnet), 10);
            var entrega = Id(EntregaEntity.Abrir(aplicacao, pessoa, [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B3", true)])], T0).Value, 21);
            var fluxo = Id(entrega.Fluxos[0], 31);
            fluxo.RegistrarSha(Sha);
            _entregas.ObterPorPublicIdAsync(entrega.PublicId, Arg.Any<CancellationToken>()).Returns(entrega);
            var acao = Id(AcaoBotEntity.CriarDeFluxo(7, 10, 31, TipoAcaoBot.Liberar, AmbienteDeploy.Producao, 0, 3, T0).Value, 601);
            acao.Iniciar(T0);
            _acoes.ObterEmExecucaoDoFluxoAsync(31, TipoAcaoBot.Liberar, Arg.Any<CancellationToken>()).Returns(acao);

            var r = await Handler().ExecutarAsync(new("liberacao", "production", entrega.PublicId, fluxo.PublicId, Sha, Caminho, "1", null, null, null, false), Ct);

            r.Errors[0].Code.Should().Be("pipeline.producao-nao-concluida");
        }

        [Theory, DisplayName("10: com Features:E7 desligada, liberacao e flag são recusados como na E5 (pipeline.processo-nao-suportado)")]
        [InlineData("liberacao")]
        [InlineData("flag")]
        public async Task SemE7Recusa(string process)
        {
            _opcoes.E7Ligada.Returns(false);
            AcaoExecutando(TipoAcaoBot.Liberar);

            var r = await Handler().ExecutarAsync(Entrada(process), Ct);

            r.Errors[0].Code.Should().Be("pipeline.processo-nao-suportado");
        }

        [Fact, DisplayName("10: Entrega já encerrada (Concluída) ainda aceita flag: o desligar e o reaplicar rodam depois dela")]
        public async Task FlagComEntregaEncerrada()
        {
            _entrega.EncerrarSeSuperada();
            typeof(EntregaEntity).GetProperty(nameof(EntregaEntity.Situacao))!.SetValue(_entrega, SituacaoEntrega.Encerrada);
            AcaoExecutando(TipoAcaoBot.AplicarFlags);

            var r = await Handler().ExecutarAsync(Entrada("flag"), Ct);

            r.IsSuccess.Should().BeTrue();
        }

        private sealed class Relogio : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => new(T0.AddMinutes(30));
        }
    }
}
