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
    // E4 review (achado 2): varredura de reconciliação da produção. Ocupação de prd cujo Fluxo já terminou (Etapa prd concluida ou Fluxo
    // Superado) e que ficou para trás (corrida perdida ou liberação recusada no webhook) é liberada pelo mesmo caminho do orquestrador
    // (AoLiberarAsync: solta e promove a fila). Uma passada = ExecutarAsync; o teste chama direto, sem timer.
    [Trait("Fatia", "E4")]
    public class ReconciliadorDaProducaoE4Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const long AppId = 7, PessoaId = 3, ProjetoId = 10;

        private readonly IOrquestradorDoFluxo _orquestrador = Substitute.For<IOrquestradorDoFluxo>();
        private readonly IConsultasDaOrquestracao _consultas = Substitute.For<IConsultasDaOrquestracao>();
        private readonly IEntregaRepositorio _entregas = Substitute.For<IEntregaRepositorio>();
        private readonly IProjetoRepositorio _projetos = Substitute.For<IProjetoRepositorio>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
        private readonly List<string> _ordem = [];
        private readonly List<OcupacaoAmbienteEntity> _ocupacoes = [];
        private readonly Dictionary<long, FluxoEntity> _fluxos = [];
        private readonly ProjetoEntity _projeto = Id(ProjetoEntity.Criar(AppId, 101, "grupo/api", "api", Stack.Dotnet), ProjetoId);
        private readonly PessoaEntity _pessoa = Id(PessoaEntity.Criar("sub-abriu", "Quem Abriu", "a@x.com", T0), PessoaId);
        private readonly AplicacaoEntity _aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, AppId);

        public ReconciliadorDaProducaoE4Tests()
        {
            _orquestrador.Ativo.Returns(true);
            _orquestrador.AoLiberarAsync(default!, default, default, default)
                .ReturnsForAnyArgs(_ => { _ordem.Add("liberar"); return Task.FromResult(Result.Sucesso()); });
            // E4b.7: depois de liberar, a prd concluída também pede a Ação `rotular` (o mock só precisa devolver sucesso, como o orquestrador inerte).
            _orquestrador.AoConcluirProducaoAsync(default!, default, default)
                .ReturnsForAnyArgs(_ => Task.FromResult(Result.Sucesso()));
            _consultas.ListarOcupacoesDaProducaoAsync(Arg.Any<CancellationToken>())
                .Returns(_ => Task.FromResult<IReadOnlyList<OcupacaoAmbienteEntity>>([.. _ocupacoes]));
            _consultas.ObterAbertaPorDoFluxoAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns((long?)PessoaId);
            _projetos.ObterPorIdAsync(ProjetoId, Arg.Any<CancellationToken>()).Returns(_projeto);
            _entregas.ObterFluxoParaDisparoAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
                .Returns(c => _fluxos.TryGetValue(c.ArgAt<long>(0), out var f) ? new FluxoParaDisparo(f, Guid.NewGuid()) : null);
            _uow.BeginTransactionAsync().Returns(_ => { _ordem.Add("begin"); return Task.CompletedTask; });
            _uow.SaveChangesAsync().Returns(_ => { _ordem.Add("save"); return Task.FromResult(1); });
            _uow.CommitAsync().Returns(_ => { _ordem.Add("commit"); return Task.CompletedTask; });
            _uow.RollbackAsync().Returns(_ => { _ordem.Add("rollback"); return Task.CompletedTask; });
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private ReconciliadorDaProducao Reconciliador()
            => new(_orquestrador, _consultas, _entregas, _projetos, _uow, new FakeLogger<ReconciliadorDaProducao>());

        // Fluxo `id` ocupando a produção; `prd`: null (não iniciada), "executando", "success", "failed".
        private FluxoEntity Ocupante(long id, string? prd, bool superado = false)
        {
            var entrega = Id(EntregaEntity.Abrir(_aplicacao, _pessoa,
                [new FluxoDaEntrega(_projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", false)])], T0).Value, id + 1000);
            var fluxo = Id(entrega.Fluxos[0], id);
            var etapa = fluxo.Etapa(EtapaDoFluxo.Prd);
            if (prd is not null)
                etapa.IniciarExecucao(500 + id, T0.AddMinutes(1)).IsSuccess.Should().BeTrue();
            if (prd is "success" or "failed")
                etapa.AplicarStatusDaPipeline(prd, T0.AddMinutes(2)).IsSuccess.Should().BeTrue();
            if (superado)
                fluxo.Superar(id + 1, T0.AddMinutes(3)).IsSuccess.Should().BeTrue();
            _fluxos[id] = fluxo;
            var ocupacao = OcupacaoAmbienteEntity.Reservar(null, ProjetoId, AmbienteDeploy.Producao, id, T0).Value!;
            _ocupacoes.Add(ocupacao);
            return fluxo;
        }

        [Theory, DisplayName("review E4 (2): ocupação da prd de Fluxo terminal (prd concluida ou Superado) é liberada num pedido do orquestrador, em transação, com o ator de quem abriu a Entrega")]
        [InlineData("success", false)]
        [InlineData("executando", true)]
        public async Task LiberaOcupacaoDeFluxoTerminal(string prd, bool superado)
        {
            Ocupante(30, prd, superado);

            var liberadas = await Reconciliador().ExecutarAsync(Ct);

            liberadas.Should().Be(1);
            await _orquestrador.Received(1).AoLiberarAsync(
                Arg.Is<ContextoDaOrquestracao>(c => c.AplicacaoId == AppId && c.PessoaId == PessoaId), ProjetoId, AmbienteDeploy.Producao, Arg.Any<CancellationToken>());
            _ordem.Should().Equal("begin", "liberar", "save", "commit");
        }

        [Theory, DisplayName("review E4 (2): prd não iniciada, executando ou falhou mantém a ocupação (falhou mantém por desenho) e nada é tocado")]
        [InlineData(null)]
        [InlineData("executando")]
        [InlineData("failed")]
        public async Task MantemOcupacaoViva(string? prd)
        {
            Ocupante(30, prd);

            var liberadas = await Reconciliador().ExecutarAsync(Ct);

            liberadas.Should().Be(0);
            await _orquestrador.DidNotReceiveWithAnyArgs().AoLiberarAsync(default!, default, default, default);
            _ordem.Should().BeEmpty();
        }

        [Fact, DisplayName("review E4 (2): E4 desligada é inerte (nem lê as ocupações)")]
        public async Task DesligadaInerte()
        {
            Ocupante(30, "success");
            _orquestrador.Ativo.Returns(false);

            (await Reconciliador().ExecutarAsync(Ct)).Should().Be(0);

            await _consultas.DidNotReceiveWithAnyArgs().ListarOcupacoesDaProducaoAsync(default);
            _ordem.Should().BeEmpty();
        }

        [Theory, DisplayName("review E4 (2): liberação recusada ou corrida perdida desfaz a transação, não derruba a passada e a próxima ocupação ainda é tratada")]
        [InlineData("recusa")]
        [InlineData("concorrencia")]
        [InlineData("unicidade")]
        public async Task FalhaNaLiberacaoNaoDerrubaAPassada(string tipo)
        {
            Ocupante(30, "success");
            _projetos.ObterPorIdAsync(ProjetoId, Arg.Any<CancellationToken>()).Returns(_projeto);
            var chamadas = 0;
            _orquestrador.AoLiberarAsync(default!, default, default, default).ReturnsForAnyArgs(_ =>
            {
                chamadas++;
                if (chamadas == 1)
                {
                    return tipo switch
                    {
                        "recusa" => Task.FromResult(Result.Falha(OcupacaoAmbienteEntity.Ocupado())),
                        "concorrencia" => throw new ConcorrenciaOtimistaException(),
                        _ => throw new ViolacaoDeUnicidadeException("ix")
                    };
                }
                return Task.FromResult(Result.Sucesso());
            });
            // Segunda ocupação (outro Projeto) na mesma passada.
            var outroProjeto = Id(ProjetoEntity.Criar(AppId, 102, "grupo/web", "web", Stack.Angular), 11);
            _projetos.ObterPorIdAsync(11, Arg.Any<CancellationToken>()).Returns(outroProjeto);
            var entrega2 = Id(EntregaEntity.Abrir(_aplicacao, _pessoa,
                [new FluxoDaEntrega(outroProjeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("F2", false)])], T0).Value, 1031);
            var fluxo2 = Id(entrega2.Fluxos[0], 31);
            fluxo2.Etapa(EtapaDoFluxo.Prd).IniciarExecucao(531, T0.AddMinutes(1)).IsSuccess.Should().BeTrue();
            fluxo2.Etapa(EtapaDoFluxo.Prd).AplicarStatusDaPipeline("success", T0.AddMinutes(2)).IsSuccess.Should().BeTrue();
            _fluxos[31] = fluxo2;
            _ocupacoes.Add(OcupacaoAmbienteEntity.Reservar(null, 11, AmbienteDeploy.Producao, 31, T0).Value!);

            var liberadas = await Reconciliador().ExecutarAsync(Ct);

            liberadas.Should().Be(1);
            chamadas.Should().Be(2);
            _ordem.Should().Contain("rollback");
            _uow.Received(1).DescartarRastreamento();
            _ordem.Count(o => o == "commit").Should().Be(1);
        }

        [Fact, DisplayName("review E4 (2): a passada é idempotente: sem ocupação sobrando não faz nada")]
        public async Task SemOcupacao()
        {
            (await Reconciliador().ExecutarAsync(Ct)).Should().Be(0);
            _ordem.Should().BeEmpty();
        }
    }
}
