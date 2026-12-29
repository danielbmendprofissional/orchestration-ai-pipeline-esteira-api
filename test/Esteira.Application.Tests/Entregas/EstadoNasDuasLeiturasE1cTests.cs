using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Common.Paginacao;
using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Queries.Listar;
using Esteira.Application.Entregas.Queries.Obter;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas
{
    // E1c.3, critério 8: `estado`, `vezDe` e o estado de cada Fluxo da lista são os da leitura da mesma Entrega (mesmas flags).
    [Trait("Fatia", "E1c")]
    public class EstadoNasDuasLeiturasE1cTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private static readonly DateTime T0 = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        private const long AppId = 7, ProjetoId = 10, FluxoId = 30, EntregaId = 20;

        private sealed record Opcoes(bool E4Ligada = true, bool E6Ligada = true, bool E7Ligada = true) : IOpcoesDaOrquestracao;

        private readonly EntregaEntity _entrega;
        private readonly FluxoEntity _fluxo;
        private readonly List<long> _emFila = [];
        private readonly List<RollbackDoProjetoEntity> _rollbacks = [];
        private readonly List<LiberacaoDaFatiaEntity> _liberacoes = [];

        public EstadoNasDuasLeiturasE1cTests()
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, AppId);
            var pessoa = Id(PessoaEntity.Criar("sub", "Fulano", "f@x.com", T0), 3);
            var projeto = Id(ProjetoEntity.Criar(AppId, 101, "g/api", "api", Stack.Dotnet), ProjetoId);
            _entrega = Id(EntregaEntity.Abrir(aplicacao, pessoa,
                [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true), new FatiaDaEntrega("B9", true)])], T0).Value, EntregaId);
            _fluxo = Id(_entrega.Fluxos[0], FluxoId);
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private static void Definir(object alvo, string propriedade, object? valor)
            => alvo.GetType().GetProperty(propriedade)!.SetValue(alvo, valor);

        private void Etapa(EtapaDoFluxo etapa, EstadoEtapa estado)
            => Definir(_fluxo.Etapa(etapa), nameof(EtapaFluxoEntity.Estado), estado);

        private void Publicada()
        {
            foreach (var etapa in _fluxo.Etapas)
                Etapa(etapa.Etapa, EstadoEtapa.Concluido);
        }

        private void Liberacao(string codigo, EstadoLiberacao estado, bool depois = false)
        {
            var l = LiberacaoDaFatiaEntity.Criar(AppId, EntregaId, codigo, false, T0);
            if (estado != EstadoLiberacao.Aguardando)
            {
                (depois ? l.LiberarDepois("sub-n", "N", T0.AddHours(1)) : l.Decidir("sub-n", "N", T0.AddHours(1))).IsSuccess.Should().BeTrue();
                if (estado == EstadoLiberacao.Liberada) l.MarcarLiberada(T0.AddHours(2));
                if (estado == EstadoLiberacao.FalhaAoLiberar) l.MarcarFalhaAoLiberar();
                if (!depois) Definir(_entrega, nameof(EntregaEntity.LiberacaoDecididaEm), (DateTime?)T0.AddHours(1));
            }

            _liberacoes.Add(l);
        }

        private void Revertido(bool aberto, bool concluido = false)
        {
            Publicada();
            Definir(_fluxo, nameof(FluxoEntity.RevertidoEm), (DateTime?)T0);
            var rollback = RollbackDoProjetoEntity.Pedir(ProjetoId, EntregaId, FluxoId, 29, new string('b', 40), "motivo do rollback", "s", "N", T0).Value;
            if (!aberto)
                Definir(rollback, nameof(RollbackDoProjetoEntity.EncerradoEm), (DateTime?)T0);
            if (concluido)
            {
                rollback.Iniciar(T0).IsSuccess.Should().BeTrue();
                rollback.Concluir(T0).IsSuccess.Should().BeTrue();
            }
            _rollbacks.Add(rollback);
        }

        // As duas leituras, cada uma com o seu handler, sobre os mesmos dados.
        private async Task<(EntregaDto Leitura, EntregaNaListaDto Item)> LerAsync(Opcoes opcoes)
        {
            var query = Substitute.For<IEntregaQuery>();
            var autorizacao = Substitute.For<IAutorizacaoAplicacao>();
            autorizacao.ObterAcessoAsync(AppId, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(true, []));
            var fila = _emFila.Select(f => new FilaDaLeitura(ProjetoId, AmbienteDeploy.Hml, f, 1)).ToList();
            query.ObterAsync(_entrega.PublicId, Arg.Any<CancellationToken>()).Returns(new EntregaParaLeitura(
                _entrega, Guid.NewGuid(), "App", "Fulano", [],
                new OrquestracaoDaLeitura(fila, [], [], new Dictionary<long, Guid>()),
                new LiberacaoDaLeitura(_liberacoes, [], []), _rollbacks));

            var leitura = await new ObterEntregaHandler(query, autorizacao, Substitute.For<IUrlDoGitLab>(), orquestracao: opcoes)
                .Handle(new ObterEntregaQuery(_entrega.PublicId), Ct);

            var lista = Substitute.For<IListaDeEntregasQuery>();
            var paginacao = new PaginacaoDto();
            lista.ListarAsync(paginacao, Arg.Any<FiltroDeEntregas>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
                .Returns(Result<PaginaDto<EntregaDaLista>>.Sucesso(new PaginaDto<EntregaDaLista>
                {
                    Itens = [new EntregaDaLista(_entrega, Guid.NewGuid(), "App", [], _emFila, _rollbacks, _liberacoes)],
                    Pagina = 1,
                    TamanhoPagina = 10,
                    Total = 1
                }));
            var pagina = await new ListarEntregasHandler(lista, Substitute.For<IUsuarioAtual>(), opcoes).Handle(new ListarEntregasQuery(paginacao), Ct);

            return (leitura.Value, pagina.Value.Itens.Single());
        }

        private async Task<EntregaNaListaDto> IguaisAsync(string estado, string? vezDe, string estadoDoFluxo, Opcoes? opcoes = null)
        {
            var (leitura, item) = await LerAsync(opcoes ?? new Opcoes());

            (leitura.Estado, leitura.VezDe, leitura.Fluxos.Single().Estado).Should().Be((estado, vezDe, estadoDoFluxo), "é o cenário montado");
            (item.Estado, item.VezDe, item.Fluxos.Single().Estado).Should().Be((leitura.Estado, leitura.VezDe, leitura.Fluxos.Single().Estado));
            return item;
        }

        [Fact, DisplayName("Critério 8: publicada sem decisão da Liberação")]
        public async Task PublicadaAguardandoLiberacao()
        {
            Publicada();
            Liberacao("B2", EstadoLiberacao.Aguardando);

            await IguaisAsync("publicada-aguardando-liberacao", "aprovador-de-negocio", "em-andamento");
        }

        [Fact, DisplayName("Critério 8: concluída pela Liberação, mesmo com Fatia que ficou aguardando")]
        public async Task ConcluidaPelaLiberacao()
        {
            Publicada();
            Liberacao("B2", EstadoLiberacao.Liberada);
            Liberacao("B9", EstadoLiberacao.Aguardando);
            Definir(_entrega, nameof(EntregaEntity.Situacao), SituacaoEntrega.Encerrada);

            var item = await IguaisAsync("concluida", null, "em-andamento");

            item.Situacao.Should().Be("concluida");
        }

        [Theory, DisplayName("Critério 8: liberando e falha ao liberar")]
        [InlineData(EstadoLiberacao.Liberando, "em-andamento")]
        [InlineData(EstadoLiberacao.FalhaAoLiberar, "bloqueada-ou-falha")]
        public async Task Liberando(EstadoLiberacao liberacao, string estado)
        {
            Publicada();
            Liberacao("B2", liberacao);

            await IguaisAsync(estado, null, "em-andamento");
        }

        [Fact, DisplayName("Critério 8: Liberar depois não entra no estado da Entrega")]
        public async Task LiberarDepoisForaDoEstado()
        {
            Publicada();
            Liberacao("B2", EstadoLiberacao.Liberando, depois: true);

            await IguaisAsync("publicada-aguardando-liberacao", "aprovador-de-negocio", "em-andamento");
        }

        [Theory, DisplayName("Critério 8: sem E7 (ou sem E4) a Liberação não conta e o item não traz `liberacao`")]
        [InlineData(true, false)]
        [InlineData(false, true)]
        public async Task SemLiberacao(bool e4, bool e7)
        {
            Publicada();
            Liberacao("B2", EstadoLiberacao.Liberada);

            var item = await IguaisAsync("em-andamento", null, "em-andamento", new Opcoes(E4Ligada: e4, E7Ligada: e7));

            item.Liberacao.Should().BeNull();
        }

        [Theory, DisplayName("Critério 8: Fluxo em fila (só com E4)")]
        [InlineData(true, "em-fila")]
        [InlineData(false, "em-andamento")]
        public async Task EmFila(bool e4, string estadoDoFluxo)
        {
            _emFila.Add(FluxoId);

            await IguaisAsync("em-andamento", null, estadoDoFluxo, new Opcoes(E4Ligada: e4));
        }

        [Theory, DisplayName("Critério 8: rollback aberto é em-rollback (só com E4 e E6)")]
        [InlineData(true, true, true, "em-rollback", "em-rollback")]
        [InlineData(true, false, true, "em-andamento", "em-andamento")]
        [InlineData(false, true, true, "em-andamento", "em-andamento")]
        [InlineData(true, true, false, "revertida", "em-andamento")]
        public async Task EmRollback(bool e4, bool e6, bool aberto, string estado, string estadoDoFluxo)
        {
            Revertido(aberto);

            await IguaisAsync(estado, null, estadoDoFluxo, new Opcoes(E4Ligada: e4, E6Ligada: e6, E7Ligada: false));
        }

        [Fact, DisplayName("Rollback concluído: a Entrega é concluída com rollback, mesmo com a trava do Projeto aberta")]
        public async Task RollbackConcluido()
        {
            Revertido(aberto: true, concluido: true);

            await IguaisAsync("revertida", null, "em-andamento", new Opcoes(E4Ligada: true, E6Ligada: true, E7Ligada: false));
        }

        [Theory, DisplayName("Critério 8: o item diz que o Fluxo foi cancelado (só com E6), como a leitura da Entrega")]
        [InlineData(true)]
        [InlineData(false)]
        public async Task FluxoCancelado(bool e6)
        {
            _fluxo.Cancelar(DestinoDoCodigo.Absorver, "motivo do cancelamento", "sub", "Fulano", T0).IsSuccess.Should().BeTrue();

            var (leitura, item) = await LerAsync(new Opcoes(E6Ligada: e6));

            item.Fluxos.Single().Cancelado.Should().Be(e6);
            (leitura.Fluxos.Single().Cancelamento is not null).Should().Be(e6);
        }

        [Theory, DisplayName("Item: `liberacao` resume as Liberações das Fatias da Entrega")]
        [InlineData("nao-iniciada", null, null)]
        [InlineData("aguardando", EstadoLiberacao.Aguardando, EstadoLiberacao.Aguardando)]
        [InlineData("aguardando", EstadoLiberacao.Liberada, EstadoLiberacao.Aguardando)]
        [InlineData("liberando", EstadoLiberacao.Liberando, EstadoLiberacao.Aguardando)]
        [InlineData("falha", EstadoLiberacao.FalhaAoLiberar, EstadoLiberacao.Liberando)]
        [InlineData("liberada", EstadoLiberacao.Liberada, EstadoLiberacao.Liberada)]
        [InlineData("nao-iniciada", EstadoLiberacao.Liberada, null)]
        public async Task ResumoDaLiberacao(string esperado, EstadoLiberacao? b2, EstadoLiberacao? b9)
        {
            Publicada();
            if (b2 is { } primeira) Liberacao("B2", primeira);
            if (b9 is { } segunda) Liberacao("B9", segunda);

            var (_, item) = await LerAsync(new Opcoes());

            item.Liberacao.Should().Be(esperado);
        }
    }
}
