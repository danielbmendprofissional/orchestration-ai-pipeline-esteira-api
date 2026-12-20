using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Pipeline;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Entregas;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas
{
    // E6 review: Fluxo cancelado é Fluxo morto para o `esteira-abrir` (como o Superado): recusa antes de qualquer gravação.
    [Trait("Fatia", "E6")]
    public class AbrirPipelineFluxoCanceladoE6Tests
    {
        private const string Caminho = "grupo/api";
        private const string Sha = "0123456789abcdef0123456789abcdef01234567";
        private static readonly DateTime T0 = new(2026, 12, 18, 10, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private readonly IProjetoPorCaminhoQuery _porCaminho = Substitute.For<IProjetoPorCaminhoQuery>();
        private readonly IEntregaRepositorio _entregas = Substitute.For<IEntregaRepositorio>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
        private readonly IOpcoesDaOrquestracao _opcoes = Substitute.For<IOpcoesDaOrquestracao>();
        private readonly EntregaEntity _entrega;
        private readonly FluxoEntity _fluxo;

        public AbrirPipelineFluxoCanceladoE6Tests()
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, 7);
            var pessoa = Id(PessoaEntity.Criar("sub-1", "Fulano", "f@x.com", T0), 3);
            var projeto = Id(ProjetoEntity.Criar(7, 101, Caminho, "api", Stack.Dotnet), 10);
            _entrega = Id(EntregaEntity.Abrir(aplicacao, pessoa,
                [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B3", true)])], T0).Value, 20);
            _fluxo = Id(_entrega.Fluxos[0], 30);
            _fluxo.RegistrarSha(Sha);
            _fluxo.Cancelar(DestinoDoCodigo.Absorver, "motivo valido", "sub-1", "Fulano", T0.AddMinutes(1)).IsSuccess.Should().BeTrue();

            _opcoes.E6Ligada.Returns(true);
            _porCaminho.ObterIdAtivoAsync(Caminho, Arg.Any<CancellationToken>()).Returns(10L);
            _entregas.ObterPorPublicIdAsync(_entrega.PublicId, Arg.Any<CancellationToken>()).Returns(_entrega);
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private AbrirPipelineHandler Handler() => new(_porCaminho, _entregas, Substitute.For<IProjetoRepositorio>(),
            Substitute.For<IOcupacaoAmbienteRepositorio>(), Substitute.For<IDestinosDaPipelineQuery>(), _uow, TimeProvider.System,
            Substitute.For<ITetoCustoDaAplicacaoQuery>(), Substitute.For<Esteira.Application.Aplicacoes.IOpcoesDosAgentes>(), opcoesDaOrquestracao: _opcoes);

        [Theory, DisplayName("E6 review: Fluxo cancelado recusa abrir/promover (qa, hml, production): pipeline.fluxo-cancelado, nada gravado")]
        [InlineData("fluxo", "qa")]
        [InlineData("promocao", "hml")]
        [InlineData("promocao", "production")]
        public async Task Recusa(string processo, string env)
        {
            var entrada = new AbrirPipelineEntrada(processo, env, _entrega.PublicId, _fluxo.PublicId, Sha, Caminho, "1", null, null, null, false);

            var r = await Handler().ExecutarAsync(entrada, Ct);

            r.IsSuccess.Should().BeFalse();
            r.Errors[0].Code.Should().Be("pipeline.fluxo-cancelado");
            await _uow.DidNotReceiveWithAnyArgs().SaveChangesAsync();
        }
    }
}
