using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Application.Common.Paginacao;
using Esteira.Application.Entregas.Queries.Listar;
using Esteira.Application.Entregas.Queries.Obter;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas
{
    // E1c.1: escopo passado à consulta e o item (situação, estado, vez e atualização) calculado sobre as Etapas.
    [Trait("Fatia", "E1c")]
    public class ListarEntregasE1cTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private static readonly DateTime T0 = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);

        private readonly IListaDeEntregasQuery _query = Substitute.For<IListaDeEntregasQuery>();
        private readonly IUsuarioAtual _usuario = Substitute.For<IUsuarioAtual>();

        private static EntregaEntity Entrega()
        {
            var aplicacao = AplicacaoEntity.Criar("App", "APP", 1, "g").Value;
            var pessoa = PessoaEntity.Criar("sub", "Fulano", "f@x.com", T0);
            var projeto = ProjetoEntity.Criar(aplicacao.Id, 2, "g/api", "api", Stack.Dotnet);
            var fluxo = new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)]);
            return EntregaEntity.Abrir(aplicacao, pessoa, [fluxo], T0).Value;
        }

        private static void Definir(object alvo, string propriedade, object valor)
            => alvo.GetType().GetProperty(propriedade)!.SetValue(alvo, valor);

        private async Task<EntregaNaListaDto> ItemAsync(EntregaEntity entrega)
        {
            var paginacao = new PaginacaoDto();
            _query.ListarAsync(paginacao, Arg.Any<FiltroDeEntregas>(), Arg.Any<string>(),Arg.Any<bool>(), Arg.Any<CancellationToken>())
                .Returns(Result<PaginaDto<EntregaDaLista>>.Sucesso(new PaginaDto<EntregaDaLista>
                {
                    Itens = [new EntregaDaLista(entrega, Guid.NewGuid(), "App", [])],
                    Pagina = 1,
                    TamanhoPagina = 10,
                    Total = 1
                }));

            var r = await new ListarEntregasHandler(_query, _usuario).Handle(new ListarEntregasQuery(paginacao), Ct);

            return r.Value.Itens.Single();
        }

        [Theory, DisplayName("Critério 1: a consulta recebe quem pergunta (sub e MOR)")]
        [InlineData(false)]
        [InlineData(true)]
        public async Task EscopoDeQuemPergunta(bool ehMor)
        {
            _usuario.Id.Returns("sub-ana");
            _usuario.EhMor.Returns(ehMor);

            await ItemAsync(Entrega());

            await _query.Received(1).ListarAsync(Arg.Any<PaginacaoDto>(), Arg.Any<FiltroDeEntregas>(), "sub-ana",ehMor, Arg.Any<CancellationToken>());
        }

        [Fact, DisplayName("Item: a vez e o estado saem das Etapas")]
        public async Task VezDasEtapas()
        {
            var entrega = Entrega();
            Definir(entrega.Fluxos[0].Etapa(EtapaDoFluxo.Qa), nameof(EtapaFluxoEntity.Estado), EstadoEtapa.AguardandoAprovacao);

            var item = await ItemAsync(entrega);

            (item.Situacao, item.Estado, item.VezDe).Should().Be(("aberta", "aguardando-aprovacao", "aprovador-tecnico"));
            item.Fluxos.Single().Estado.Should().Be("aguardando-aprovacao");
        }

        [Fact, DisplayName("Item: Entrega Cancelada mostra cancelada, sem vez")]
        public async Task Cancelada()
        {
            var entrega = Entrega();
            Definir(entrega.Fluxos[0].Etapa(EtapaDoFluxo.Qa), nameof(EtapaFluxoEntity.Estado), EstadoEtapa.AguardandoAprovacao);
            Definir(entrega, nameof(EntregaEntity.Situacao), SituacaoEntrega.Cancelada);

            var item = await ItemAsync(entrega);

            (item.Situacao, item.Estado, item.VezDe).Should().Be(("cancelada", "cancelada", (string?)null));
        }

        [Fact, DisplayName("Item: Encerrada com todos os Fluxos superados é cancelada na situação e superada no estado")]
        public async Task Superada()
        {
            var entrega = Entrega();
            entrega.Fluxos[0].Superar(99, T0).IsSuccess.Should().BeTrue();
            entrega.EncerrarSeSuperada().Should().BeTrue();

            var item = await ItemAsync(entrega);

            (item.Situacao, item.Estado).Should().Be(("cancelada", "superada"));
        }

        [Fact, DisplayName("Item: Encerrada que não foi superada é concluida")]
        public async Task Encerrada()
        {
            var entrega = Entrega();
            Definir(entrega, nameof(EntregaEntity.Situacao), SituacaoEntrega.Encerrada);

            (await ItemAsync(entrega)).Situacao.Should().Be("concluida");
        }

        [Theory, DisplayName("Item: atualizadaEm é o mais recente entre a abertura, as Etapas e a decisão da Liberação")]
        [InlineData(5, null, 5)]
        [InlineData(5, 9, 9)]
        [InlineData(null, null, 0)]
        public async Task AtualizadaEm(int? etapa, int? liberacao, int esperado)
        {
            var entrega = Entrega();
            if (etapa is { } e)
                Definir(entrega.Fluxos[0].Etapa(EtapaDoFluxo.Hml), nameof(EtapaFluxoEntity.AtualizadaEm), T0.AddHours(e));
            if (liberacao is { } l)
                Definir(entrega, nameof(EntregaEntity.LiberacaoDecididaEm), (DateTime?)T0.AddHours(l)!);

            (await ItemAsync(entrega)).AtualizadaEm.Should().Be(T0.AddHours(esperado));
        }
    }
}
