using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Pipeline;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas.Liberacao
{
    // E7.1 (critério 3): o `feature_flags` de produção do `esteira-abrir` (fluxo e promocao) vem do banco com Features:E7 ligada;
    // desligada, tudo false como na E5. Portas substituídas.
    [Trait("Fatia", "E7")]
    public class AbrirPipelineFlagsE7Tests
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
        private readonly EntregaEntity _entrega;
        private readonly FluxoEntity _fluxo;

        public AbrirPipelineFlagsE7Tests()
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, 7);
            var pessoa = Id(PessoaEntity.Criar("sub-1", "Fulano", "f@x.com", T0), 3);
            var projeto = Id(ProjetoEntity.Criar(7, 101, Caminho, "api", Stack.Dotnet), 10);
            _entrega = Id(EntregaEntity.Abrir(aplicacao, pessoa,
                [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B3", true), new FatiaDaEntrega("B4", true), new FatiaDaEntrega("B5", false)])], T0).Value, 20);
            _fluxo = Id(_entrega.Fluxos[0], 30);
            _fluxo.RegistrarSha(Sha);

            _porCaminho.ObterIdAtivoAsync(Caminho, Arg.Any<CancellationToken>()).Returns(10L);
            _entregas.ObterPorPublicIdAsync(_entrega.PublicId, Arg.Any<CancellationToken>()).Returns(_entrega);
            foreach (var a in new[] { AmbienteDeploy.Qa, AmbienteDeploy.Hml, AmbienteDeploy.Producao })
                _projetos.ObterAmbienteAsync(10, a, Arg.Any<CancellationToken>()).Returns(AmbienteProjetoEntity.Criar(10, a, true).Value);
            _ocupacoes.ReservarAsync(default, default, default, default, default).ReturnsForAnyArgs(Result.Sucesso());
            _destinos.ListarAsync(default, default, default).ReturnsForAnyArgs(Task.FromResult<IReadOnlyList<DestinoNaResposta>>([]));
            _liberacoes.ListarFlagsDeProducaoAsync(10, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlyList<FlagDeProducao>>([new FlagDeProducao("B1", true), new FlagDeProducao("B3", true)]));
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private AbrirPipelineHandler Handler() => new(_porCaminho, _entregas, _projetos, _ocupacoes, _destinos, _uow, new Relogio(), _teto, _agentes,
            opcoesDaOrquestracao: _opcoes, liberacoes: _liberacoes);

        private AbrirPipelineEntrada Entrada(string process, string env)
            => new(process, env, _entrega.PublicId, _fluxo.PublicId, Sha, Caminho, "1", null, process == "fluxo" && env == "production" ? "fulano" : null,
                process == "fluxo" && env == "production" ? "urgente" : null, false);

        [Theory, DisplayName("3: Features:E7 ligada, produção (fluxo e promocao) devolve o estado completo do banco mais as do Fluxo sem linha como false")]
        [InlineData("fluxo", "production")]
        [InlineData("promocao", "production")]
        public async Task ProducaoVemDoBanco(string process, string env)
        {
            _opcoes.E7Ligada.Returns(true);

            var r = await Handler().ExecutarAsync(Entrada(process, env), Ct);

            r.IsSuccess.Should().BeTrue();
            r.Value.FeatureFlags.Should().Be("B1=true,B3=true,B4=false");
        }

        [Theory, DisplayName("3: Features:E7 desligada, produção devolve só as Fatias com flag do Fluxo como false (E5), sem consultar o banco")]
        [InlineData("fluxo", "production")]
        [InlineData("promocao", "production")]
        public async Task SemE7TudoFalse(string process, string env)
        {
            _opcoes.E7Ligada.Returns(false);

            var r = await Handler().ExecutarAsync(Entrada(process, env), Ct);

            r.Value.FeatureFlags.Should().Be("B3=false,B4=false");
            await _liberacoes.DidNotReceiveWithAnyArgs().ListarFlagsDeProducaoAsync(default, default);
        }

        [Fact, DisplayName("3: qa segue derivado do Fluxo (tudo true), mesmo com Features:E7 ligada")]
        public async Task QaNaoMuda()
        {
            _opcoes.E7Ligada.Returns(true);

            var r = await Handler().ExecutarAsync(Entrada("fluxo", "qa"), Ct);

            r.Value.FeatureFlags.Should().Be("B3=true,B4=true");
            await _liberacoes.DidNotReceiveWithAnyArgs().ListarFlagsDeProducaoAsync(default, default);
        }

        private sealed class Relogio : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => new(T0.AddMinutes(30));
        }
    }
}
