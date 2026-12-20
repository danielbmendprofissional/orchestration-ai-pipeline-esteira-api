using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Pipeline;
using Esteira.Application.Entregas.Rollback;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Entregas;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas
{
    // E6.5 (critério 14): com o Projeto em rollback o `esteira-abrir` recusa promover Fluxo para a produção (`promocao` e `fluxo`/Atalho):
    // 409 pipeline.projeto-em-rollback, sem gravar. Sem Features:E6 a trava não existe.
    [Trait("Fatia", "E6")]
    public class AbrirPipelineProjetoEmRollbackE6Tests
    {
        private const string Caminho = "grupo/api";
        private const string Sha = "0123456789abcdef0123456789abcdef01234567";
        private static readonly DateTime T0 = new(2026, 12, 18, 10, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private readonly IProjetoPorCaminhoQuery _porCaminho = Substitute.For<IProjetoPorCaminhoQuery>();
        private readonly IEntregaRepositorio _entregas = Substitute.For<IEntregaRepositorio>();
        private readonly IProjetoRepositorio _projetos = Substitute.For<IProjetoRepositorio>();
        private readonly IOcupacaoAmbienteRepositorio _ocupacoes = Substitute.For<IOcupacaoAmbienteRepositorio>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
        private readonly IRollbackRepositorio _rollbacks = Substitute.For<IRollbackRepositorio>();
        private readonly IOpcoesDaOrquestracao _opcoes = Substitute.For<IOpcoesDaOrquestracao>();
        private readonly EntregaEntity _entrega;
        private readonly FluxoEntity _fluxo;

        public AbrirPipelineProjetoEmRollbackE6Tests()
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, 7);
            var pessoa = Id(PessoaEntity.Criar("sub-1", "Fulano", "f@x.com", T0), 3);
            var projeto = Id(ProjetoEntity.Criar(7, 101, Caminho, "api", Stack.Dotnet), 10);
            _entrega = Id(EntregaEntity.Abrir(aplicacao, pessoa,
                [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B3", true)])], T0).Value, 20);
            _fluxo = Id(_entrega.Fluxos[0], 30);
            _fluxo.RegistrarSha(Sha);

            _opcoes.E6Ligada.Returns(true);
            _ocupacoes.ReservarAsync(default, default, default, default, default).ReturnsForAnyArgs(Esteira.Domain.Common.Resultados.Result.Sucesso());
            _porCaminho.ObterIdAtivoAsync(Caminho, Arg.Any<CancellationToken>()).Returns(10L);
            _entregas.ObterPorPublicIdAsync(_entrega.PublicId, Arg.Any<CancellationToken>()).Returns(_entrega);
            _projetos.ObterAmbienteAsync(10, AmbienteDeploy.Producao, Arg.Any<CancellationToken>())
                .Returns(AmbienteProjetoEntity.Criar(10, AmbienteDeploy.Producao, true).Value);
            _rollbacks.ObterAbertoDoProjetoAsync(10, Arg.Any<CancellationToken>())
                .Returns(RollbackDoProjetoEntity.Pedir(10, 19, 29, 28, Sha, "motivo do rollback", "sub-9", "Beltrano", T0).Value);
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private AbrirPipelineHandler Handler() => new(_porCaminho, _entregas, _projetos, _ocupacoes,
            Substitute.For<IDestinosDaPipelineQuery>(), _uow, TimeProvider.System, Substitute.For<ITetoCustoDaAplicacaoQuery>(),
            Substitute.For<Esteira.Application.Aplicacoes.IOpcoesDosAgentes>(), opcoesDaOrquestracao: _opcoes, rollbacks: _rollbacks);

        private AbrirPipelineEntrada Entrada(string processo, string sha = Sha)
            => new(processo, "production", _entrega.PublicId, _fluxo.PublicId, sha, Caminho, "1", null, "atalho-por", "motivo do atalho", false);

        [Theory, DisplayName("14: Projeto em rollback recusa promover o Fluxo para a produção (promocao e Atalho): pipeline.projeto-em-rollback, nada gravado")]
        [InlineData("promocao")]
        [InlineData("fluxo")]
        public async Task Recusa(string processo)
        {
            var r = await Handler().ExecutarAsync(Entrada(processo), Ct);

            r.IsSuccess.Should().BeFalse();
            r.Errors[0].Code.Should().Be("pipeline.projeto-em-rollback");
            await _uow.DidNotReceiveWithAnyArgs().SaveChangesAsync();
            await _ocupacoes.DidNotReceiveWithAnyArgs().ReservarAsync(default, default, default, default, default);
        }

        [Fact, DisplayName("19: sem Features:E6 a trava não existe (o Fluxo segue até o passo do SHA)")]
        public async Task SemE6()
        {
            _opcoes.E6Ligada.Returns(false);

            var r = await Handler().ExecutarAsync(Entrada("promocao", "fedcba9876543210fedcba9876543210fedcba98"), Ct);

            r.Errors[0].Code.Should().Be("pipeline.sha-diferente");
        }
    }
}
