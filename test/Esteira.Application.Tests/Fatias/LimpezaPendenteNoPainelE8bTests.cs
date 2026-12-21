using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Common.Paginacao;
using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Liberacao;
using Esteira.Application.Fatias;
using Esteira.Application.Fatias.Consultas;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Fatias;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using NSubstitute;

namespace Esteira.Application.Tests.Fatias
{
    // E8b.3, critérios 1, 2, 3 e 11: limpezaPendente, vencida e prazoDias no Painel, nas duas origens da Fatia Excluída.
    [Trait("Fatia", "E8b")]
    public class LimpezaPendenteNoPainelE8bTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private sealed class RelogioFixo(DateTimeOffset agora) : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => agora;
        }

        private static readonly DateTimeOffset Agora = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
        private static readonly Guid Entrega = Guid.NewGuid();

        private readonly IPainelAplicacaoQuery _apps = Substitute.For<IPainelAplicacaoQuery>();
        private readonly IPainelDeFatias _painel = Substitute.For<IPainelDeFatias>();
        private readonly IUsuarioAtual _usuario = Substitute.For<IUsuarioAtual>();
        private readonly IOpcoesDaOrquestracao _opcoes = Substitute.For<IOpcoesDaOrquestracao>();
        private readonly IOpcoesDaEntrega _opcoesEntrega = Substitute.For<IOpcoesDaEntrega>();
        private readonly ILiberacoesDoPainelQuery _query = Substitute.For<ILiberacoesDoPainelQuery>();
        private readonly IAcessoAplicacaoQuery _acesso = Substitute.For<IAcessoAplicacaoQuery>();
        private readonly IAutorizacaoAplicacao _autorizacao = Substitute.For<IAutorizacaoAplicacao>();
        private readonly IEntregasDasFatiasQuery _entregas = Substitute.For<IEntregasDasFatiasQuery>();
        private IReadOnlyList<FatiaLida> _mapa = [];

        private static readonly AplicacaoNoPainel Alfa = new(
            Guid.NewGuid(), "Alfa", "ALF", "g/alfa", 10, "g/alfa/ws", [new ProjetoNoPainel(RepositorioFatia.Api, 1, "g/alfa/api", 100)], 30);

        private static FatiaLida Fatia(string codigo, EstadoDaFatia estado, string status = "feito", string? limpezaDe = null) => new(
            codigo, $"Título {codigo}", status, true, [RepositorioFatia.Api], "baixo", true, $"specs/{codigo}.md", 7,
            new ResultadoDeEstado(estado, null, false, false), false, null, true, [], limpezaDe);

        public LimpezaPendenteNoPainelE8bTests()
        {
            _usuario.Id.Returns("sub-1");
            _apps.ListarVisiveisAsync("sub-1", false, Arg.Any<CancellationToken>()).Returns(_ => [Alfa]);
            _painel.ObterAsync(Arg.Any<IReadOnlyList<AplicacaoDoPainel>>(), Arg.Any<CancellationToken>()).Returns(ci =>
                (IReadOnlyList<ResultadoDoPainel>)ci.Arg<IReadOnlyList<AplicacaoDoPainel>>().Select(e => new ResultadoDoPainel(
                    e.Chave, SituacaoDoPainel.Ok, _mapa, Agora, false, null)).ToList());

            _opcoes.E7bLigada.Returns(true);
            _opcoesEntrega.E1aLigada.Returns(true);
            _opcoesEntrega.E8Ligada.Returns(true);
            _opcoesEntrega.E8bLigada.Returns(true);
            _acesso.ResolverIdAsync(Alfa.Id, Arg.Any<CancellationToken>()).Returns(42L);
            _autorizacao.ObterAcessoAsync(42L, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(false, [PapelAplicacao.AprovadorNegocio]));
            _entregas.ListarAsync(Alfa.Id, Arg.Any<CancellationToken>()).Returns(new Dictionary<string, Guid>());
            Linhas([]);
            Exclusoes([]);
        }

        private void Linhas(params LiberacaoNoPainel[] linhas)
            => _query.ListarAsync(Arg.Any<IReadOnlyList<Guid>>(), Arg.Any<CancellationToken>())
                .Returns(new Dictionary<Guid, IReadOnlyList<LiberacaoNoPainel>> { [Alfa.Id] = linhas });

        private void Exclusoes(params ExclusaoNoPainel[] linhas)
            => _query.ListarExclusoesAsync(Arg.Any<IReadOnlyList<Guid>>(), Arg.Any<CancellationToken>())
                .Returns(new Dictionary<Guid, IReadOnlyList<ExclusaoNoPainel>> { [Alfa.Id] = linhas });

        private static ExclusaoNoPainel Excl(string codigo, int diasAtras, long? issue = 33, bool semFlag = false)
            => new(codigo, semFlag, issue, Agora.UtcDateTime.AddDays(-diasAtras).AddHours(-2), "Caio", "Não vamos mais usar");

        private static LiberacaoNoPainel Excluida(string codigo, int diasAtras, long? issue = null, bool semFlag = false)
            => new(codigo, EstadoLiberacao.Excluida, semFlag, Agora.UtcDateTime.AddDays(-90), false, "Bia", "Caio", "Saiu do escopo", Entrega, true,
                Agora.UtcDateTime.AddDays(-diasAtras).AddHours(-2), issue);

        private static LiberacaoNoPainel Aguardando(string codigo, int diasAtras)
            => new(codigo, EstadoLiberacao.Aguardando, false, Agora.UtcDateTime.AddDays(-diasAtras).AddHours(-2), false, "Bia", null, null, Entrega, true);

        private Task<Result<PainelListaDto>> Listar(string? aba = "todas")
            => new ListarFatiasHandler(_apps, _painel, _usuario, null,
                    new SobreposicaoDaLiberacao(_opcoes, _query, _acesso, _autorizacao, new RelogioFixo(Agora), _opcoesEntrega), _entregas, _opcoesEntrega)
                .Handle(new ListarFatiasQuery(new PaginacaoDto { TamanhoPagina = 100 }, aba, null, null, null), Ct);

        private static FatiaDoPainelDto Item(Result<PainelListaDto> r, string codigo) => r.Value.Itens.Single(i => i.Codigo == codigo);

        [Fact]
        public async Task Fatia_excluida_sem_linha_L_no_mapa_sai_com_limpezaPendente_idade_e_prazo()
        {
            _mapa = [Fatia("X1", EstadoDaFatia.ProntaParaEntrega)];
            Exclusoes(Excl("X1", 4));

            var x = Item(await Listar(), "X1").Exclusao!;

            (x.LimpezaPendente, x.IdadeDias, x.PrazoDias, x.Vencida).Should().Be((true, 4, 30, false));
            x.IssueDeLimpeza!.Numero.Should().Be(33);
        }

        [Fact]
        public async Task Linha_L_pendente_no_mapa_mantem_a_limpeza_pendente_e_feito_tira_da_pendencia_sem_deixar_de_ser_excluida()
        {
            _mapa = [Fatia("X1", EstadoDaFatia.ProntaParaEntrega), Fatia("X1-L", EstadoDaFatia.EmExecucao, status: "em-execucao", limpezaDe: "X1")];
            Exclusoes(Excl("X1", 4));
            (await Listar()).Value.Itens.Single(i => i.Codigo == "X1").Exclusao!.LimpezaPendente.Should().BeTrue();

            _mapa = [Fatia("X1", EstadoDaFatia.ProntaParaEntrega), Fatia("X1-L", EstadoDaFatia.ProntaParaEntrega, status: "feito", limpezaDe: "X1")];
            var r = await Listar();

            var item = Item(r, "X1");
            item.Estado.Should().Be("excluida");
            item.Exclusao!.LimpezaPendente.Should().BeFalse();
            item.Exclusao.Vencida.Should().BeFalse("limpeza feita nunca é vencida");
        }

        [Fact]
        public async Task Vencida_so_depois_do_prazo_o_dia_do_prazo_nao_vence()
        {
            _mapa = [Fatia("X1", EstadoDaFatia.ProntaParaEntrega), Fatia("X2", EstadoDaFatia.ProntaParaEntrega)];
            Exclusoes(Excl("X1", 30), Excl("X2", 31));

            var r = await Listar();

            Item(r, "X1").Exclusao!.Vencida.Should().BeFalse();
            Item(r, "X2").Exclusao!.Vencida.Should().BeTrue();
        }

        [Fact]
        public async Task Prazo_vem_da_Aplicacao()
        {
            _apps.ListarVisiveisAsync("sub-1", false, Arg.Any<CancellationToken>()).Returns(_ => [Alfa with { PrazoLimpezaDias = 7 }]);
            _mapa = [Fatia("X1", EstadoDaFatia.ProntaParaEntrega)];
            Exclusoes(Excl("X1", 8));

            var x = Item(await Listar(), "X1").Exclusao!;

            (x.PrazoDias, x.Vencida).Should().Be((7, true));
        }

        [Fact]
        public async Task Aguardando_excluida_sai_como_Excluida_com_o_mesmo_exclusao_da_E8()
        {
            _mapa = [Fatia("A5", EstadoDaFatia.ProntaParaEntrega)];
            Linhas(Excluida("A5", 5, issue: 77));

            var item = Item(await Listar(), "A5");

            item.Estado.Should().Be("excluida");
            item.Permissoes.Should().Be(new PermissoesDaLiberacaoDto(false, false));
            var x = item.Exclusao!;
            (x.ExcluidaPor, x.Motivo, x.IdadeDias, x.SemFlag, x.LimpezaPendente, x.PrazoDias, x.PodePedirLimpeza).Should().Be(("Caio", "Saiu do escopo", 5, false, true, 30, false));
            x.IssueDeLimpeza.Should().Be(new IssueDeLimpezaDto(77, "/g/alfa/ws/-/issues/77"));
        }

        [Fact]
        public async Task Aguardando_excluida_sem_issue_pode_pedir_limpeza_e_conta_a_idade_desde_a_exclusao_e_nao_da_publicacao()
        {
            _mapa = [Fatia("A5", EstadoDaFatia.ProntaParaEntrega)];
            Linhas(Excluida("A5", 2, issue: null));

            var x = Item(await Listar(), "A5").Exclusao!;

            (x.IdadeDias, x.IssueDeLimpeza, x.PodePedirLimpeza, x.Vencida).Should().Be((2, null, true, false));
        }

        [Fact]
        public async Task Aguardando_excluida_com_linha_L_feito_nao_esta_mais_pendente()
        {
            _mapa = [Fatia("A5", EstadoDaFatia.ProntaParaEntrega), Fatia("A5-L", EstadoDaFatia.ProntaParaEntrega, status: "feito", limpezaDe: "A5")];
            Linhas(Excluida("A5", 40, issue: 77));

            Item(await Listar(), "A5").Exclusao!.LimpezaPendente.Should().BeFalse();
        }

        [Fact]
        public async Task Fatia_aguardando_vencida_depois_do_prazo_e_nao_no_dia_do_prazo()
        {
            _mapa = [Fatia("A1", EstadoDaFatia.ProntaParaEntrega), Fatia("A2", EstadoDaFatia.ProntaParaEntrega)];
            Linhas(Aguardando("A1", 30), Aguardando("A2", 31));

            var r = await Listar();

            (Item(r, "A1").Liberacao!.Vencida, Item(r, "A1").Liberacao!.PrazoDias).Should().Be((false, 30));
            Item(r, "A2").Liberacao!.Vencida.Should().BeTrue();
            Item(r, "A2").Exclusao.Should().BeNull();
        }

        [Fact]
        public async Task Com_E8b_desligada_nada_novo_aparece_e_a_aguardando_excluida_segue_a_forma_da_E7b()
        {
            _opcoesEntrega.E8bLigada.Returns(false);
            _mapa = [Fatia("X1", EstadoDaFatia.ProntaParaEntrega), Fatia("A1", EstadoDaFatia.ProntaParaEntrega), Fatia("A5", EstadoDaFatia.ProntaParaEntrega)];
            Exclusoes(Excl("X1", 40));
            Linhas(Aguardando("A1", 40), Excluida("A5", 40, issue: 77));

            var r = await Listar();

            var x = Item(r, "X1").Exclusao!;
            (x.LimpezaPendente, x.Vencida, x.PrazoDias).Should().Be((null, null, null));
            (Item(r, "A1").Liberacao!.Vencida, Item(r, "A1").Liberacao!.PrazoDias).Should().Be((null, null));
            var a5 = Item(r, "A5");
            a5.Exclusao.Should().BeNull();
            a5.Liberacao!.Estado.Should().Be("excluida");
        }

        [Fact]
        public async Task Painel_do_GitLab_indisponivel_nao_presume_pendencia()
        {
            _painel.ObterAsync(Arg.Any<IReadOnlyList<AplicacaoDoPainel>>(), Arg.Any<CancellationToken>()).Returns(ci =>
                (IReadOnlyList<ResultadoDoPainel>)ci.Arg<IReadOnlyList<AplicacaoDoPainel>>().Select(e => new ResultadoDoPainel(
                    e.Chave, SituacaoDoPainel.Falha, [], null, false, new Erro("gitlab.indisponivel", "fora", TipoErro.Failure))).ToList());
            Exclusoes(Excl("X1", 4));

            var r = await Listar();

            r.Value.Itens.Should().BeEmpty();
            r.Value.Avisos.Should().ContainSingle(a => a.Codigo == "gitlab.indisponivel");
        }
    }
}
