using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Entregas.Orquestracao;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using Microsoft.Extensions.Logging.Testing;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas
{
    // E4b.7 (achado da corrida "duas reconciliações"): o AoLiberarAsync solta quem ocupa a produção AGORA, não o Fluxo que a passada listou.
    // Duas passadas simultâneas listam a mesma ocupação terminal; a primeira libera e promove o próximo da fila; a segunda, com a lista velha,
    // soltaria o Fluxo recém-promovido (vivo). Dentro da transação a passada confere que a ocupação listada ainda é a vigente.
    [Trait("Fatia", "E4b")]
    public class ReconciliadorOcupacaoVigenteE4bTests
    {
        private static readonly DateTime T0 = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const long AppId = 7, PessoaId = 3, ProjetoId = 10, FluxoId = 30;

        private readonly IOrquestradorDoFluxo _orquestrador = Substitute.For<IOrquestradorDoFluxo>();
        private readonly IConsultasDaOrquestracao _consultas = Substitute.For<IConsultasDaOrquestracao>();
        private readonly IEntregaRepositorio _entregas = Substitute.For<IEntregaRepositorio>();
        private readonly IProjetoRepositorio _projetos = Substitute.For<IProjetoRepositorio>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        [Fact, DisplayName("E4b: ocupação listada que já não é a vigente dentro da transação (outra passada liberou e promoveu) não solta ninguém: rollback e 0 liberadas")]
        public async Task OcupacaoQueDeixouDeSerAVigenteNaoLibera()
        {
            var projeto = Id(ProjetoEntity.Criar(AppId, 101, "grupo/api", "api", Stack.Dotnet), ProjetoId);
            var pessoa = Id(PessoaEntity.Criar("sub-abriu", "Quem Abriu", "a@x.com", T0), PessoaId);
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, AppId);
            var entrega = Id(EntregaEntity.Abrir(aplicacao, pessoa,
                [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", false)])], T0).Value, FluxoId + 1000);
            var fluxo = Id(entrega.Fluxos[0], FluxoId);
            var etapa = fluxo.Etapa(EtapaDoFluxo.Prd);
            etapa.IniciarExecucao(530, T0.AddMinutes(1)).IsSuccess.Should().BeTrue();
            etapa.AplicarStatusDaPipeline("success", T0.AddMinutes(2)).IsSuccess.Should().BeTrue();
            var ocupacao = OcupacaoAmbienteEntity.Reservar(null, ProjetoId, AmbienteDeploy.Producao, FluxoId, T0).Value!;

            _orquestrador.Ativo.Returns(true);
            _orquestrador.AoLiberarAsync(default!, default, default, default).ReturnsForAnyArgs(Task.FromResult(Result.Sucesso()));
            _orquestrador.AoConcluirProducaoAsync(default!, default, default).ReturnsForAnyArgs(Task.FromResult(Result.Sucesso()));
            // 1ª leitura (a lista da passada): o Fluxo 30 ocupa. 2ª (dentro da transação): outra passada já o liberou e promoveu o próximo.
            _consultas.ListarOcupacoesDaProducaoAsync(Arg.Any<CancellationToken>()).Returns(
                Task.FromResult<IReadOnlyList<OcupacaoAmbienteEntity>>([ocupacao]),
                Task.FromResult<IReadOnlyList<OcupacaoAmbienteEntity>>([OcupacaoAmbienteEntity.Reservar(null, ProjetoId, AmbienteDeploy.Producao, FluxoId + 1, T0).Value!]));
            _consultas.ObterAbertaPorDoFluxoAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns((long?)PessoaId);
            _projetos.ObterPorIdAsync(ProjetoId, Arg.Any<CancellationToken>()).Returns(projeto);
            _entregas.ObterFluxoParaDisparoAsync(FluxoId, Arg.Any<CancellationToken>()).Returns(new FluxoParaDisparo(fluxo, Guid.NewGuid()));

            var reconciliador = new ReconciliadorDaProducao(_orquestrador, _consultas, _entregas, _projetos, _uow, new FakeLogger<ReconciliadorDaProducao>());
            var liberadas = await reconciliador.ExecutarAsync(Ct);

            liberadas.Should().Be(0);
            await _orquestrador.DidNotReceiveWithAnyArgs().AoLiberarAsync(default!, default, default, default);
            await _uow.DidNotReceive().CommitAsync();
            await _uow.Received().RollbackAsync();
        }
    }
}
