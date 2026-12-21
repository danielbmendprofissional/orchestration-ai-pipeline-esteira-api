using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Common.Paginacao;
using Esteira.Application.Entregas;
using Esteira.Application.Fatias;
using Esteira.Application.Fatias.Consultas;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Fatias;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using NSubstitute;

namespace Esteira.Application.Tests.Fatias
{
    // E8.4, critérios 4 (Painel) : a FatiaExcluida se soma à sobreposição do Painel, e a Fatia Pronta sem linha ganha podeExcluir.
    [Trait("Fatia", "E8")]
    public class ExclusaoNoPainelE8Tests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private sealed class RelogioFixo(DateTimeOffset agora) : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => agora;
        }

        private static readonly DateTimeOffset Agora = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

        private readonly IPainelAplicacaoQuery _apps = Substitute.For<IPainelAplicacaoQuery>();
        private readonly IPainelDeFatias _painel = Substitute.For<IPainelDeFatias>();
        private readonly IUsuarioAtual _usuario = Substitute.For<IUsuarioAtual>();
        private readonly IOpcoesDaOrquestracao _opcoes = Substitute.For<IOpcoesDaOrquestracao>();
        private readonly IOpcoesDaEntrega _opcoesEntrega = Substitute.For<IOpcoesDaEntrega>();
        private readonly ILiberacoesDoPainelQuery _query = Substitute.For<ILiberacoesDoPainelQuery>();
        private readonly IAcessoAplicacaoQuery _acesso = Substitute.For<IAcessoAplicacaoQuery>();
        private readonly IAutorizacaoAplicacao _autorizacao = Substitute.For<IAutorizacaoAplicacao>();
        private readonly IEntregasDasFatiasQuery _entregas = Substitute.For<IEntregasDasFatiasQuery>();

        private static readonly AplicacaoNoPainel Alfa = new(
            Guid.NewGuid(), "Alfa", "ALF", "g/alfa", 10, "g/alfa/ws", [new ProjetoNoPainel(RepositorioFatia.Api, 1, "g/alfa/api", 100)]);

        private static FatiaLida Fatia(string codigo, EstadoDaFatia estado, bool flagConhecido = true, bool flag = true) => new(
            codigo, $"Título {codigo}", "feito", true, [RepositorioFatia.Api], "baixo", true, $"specs/{codigo}.md", 7,
            new ResultadoDeEstado(estado, null, false, false), false, null, flag, [], null, flagConhecido);

        public ExclusaoNoPainelE8Tests()
        {
            _usuario.Id.Returns("sub-1");
            _apps.ListarVisiveisAsync("sub-1", false, Arg.Any<CancellationToken>()).Returns([Alfa]);
            _painel.ObterAsync(Arg.Any<IReadOnlyList<AplicacaoDoPainel>>(), Arg.Any<CancellationToken>()).Returns(ci =>
                (IReadOnlyList<ResultadoDoPainel>)ci.Arg<IReadOnlyList<AplicacaoDoPainel>>().Select(e => new ResultadoDoPainel(
                    e.Chave, SituacaoDoPainel.Ok,
                    [
                        Fatia("X1", EstadoDaFatia.ProntaParaEntrega),                          // excluída, com issue
                        Fatia("X2", EstadoDaFatia.ProntaParaEntrega, flag: false),             // excluída sem flag, sem issue (GitLab falhou)
                        Fatia("P1", EstadoDaFatia.ProntaParaEntrega),                          // pronta livre
                        Fatia("P2", EstadoDaFatia.ProntaParaEntrega),                          // pronta em Entrega aberta
                        Fatia("P3", EstadoDaFatia.ProntaParaEntrega, flagConhecido: false),    // flag desconhecido
                        Fatia("A7", EstadoDaFatia.EmExecucao),
                    ], Agora, false, null)).ToList());

            _opcoes.E7bLigada.Returns(true);
            _opcoesEntrega.E1aLigada.Returns(true);
            _opcoesEntrega.E8Ligada.Returns(true);
            _acesso.ResolverIdAsync(Alfa.Id, Arg.Any<CancellationToken>()).Returns(42L);
            Papeis(PapelAplicacao.AprovadorNegocio);
            _entregas.ListarAsync(Alfa.Id, Arg.Any<CancellationToken>()).Returns(new Dictionary<string, Guid> { ["P2"] = Guid.NewGuid() });
            _query.ListarAsync(Arg.Any<IReadOnlyList<Guid>>(), Arg.Any<CancellationToken>())
                .Returns(new Dictionary<Guid, IReadOnlyList<LiberacaoNoPainel>>());
            _query.ListarExclusoesAsync(Arg.Any<IReadOnlyList<Guid>>(), Arg.Any<CancellationToken>()).Returns(new Dictionary<Guid, IReadOnlyList<ExclusaoNoPainel>>
            {
                [Alfa.Id] =
                [
                    new ExclusaoNoPainel("X1", false, 33, Agora.UtcDateTime.AddDays(-4).AddHours(-2), "Caio", "Não vamos mais usar"),
                    new ExclusaoNoPainel("X2", true, null, Agora.UtcDateTime.AddHours(-1), "Caio", "Saiu do escopo"),
                ],
            });
        }

        private void Papeis(params PapelAplicacao[] papeis)
            => _autorizacao.ObterAcessoAsync(42L, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(false, papeis));

        private Task<Result<PainelListaDto>> Listar(string? aba)
            => new ListarFatiasHandler(_apps, _painel, _usuario, null,
                    new SobreposicaoDaLiberacao(_opcoes, _query, _acesso, _autorizacao, new RelogioFixo(Agora), _opcoesEntrega), _entregas, _opcoesEntrega)
                .Handle(new ListarFatiasQuery(new PaginacaoDto { TamanhoPagina = 100 }, aba, null, null, null), Ct);

        [Fact]
        public async Task Fatia_excluida_aparece_em_todas_como_excluida_com_exclusao_e_podeExcluir_falso()
        {
            var r = await Listar("todas");

            var x1 = r.Value.Itens.Single(i => i.Codigo == "X1");
            x1.Estado.Should().Be("excluida");
            x1.Exclusao.Should().NotBeNull();
            (x1.Exclusao!.ExcluidaPor, x1.Exclusao.Motivo, x1.Exclusao.IdadeDias, x1.Exclusao.SemFlag).Should().Be(("Caio", "Não vamos mais usar", 4, false));
            x1.Exclusao.IssueDeLimpeza.Should().Be(new Esteira.Application.Entregas.Liberacao.IssueDeLimpezaDto(33, "/g/alfa/ws/-/issues/33"));
            x1.Permissoes.Should().Be(new PermissoesDaLiberacaoDto(false, false));

            var x2 = r.Value.Itens.Single(i => i.Codigo == "X2");
            x2.Exclusao!.SemFlag.Should().BeTrue();
            x2.Exclusao.IssueDeLimpeza.Should().BeNull();
        }

        [Fact]
        public async Task PodePedirLimpeza_so_sem_issue_e_para_quem_tem_ExcluirFatia()
        {
            var r = await Listar("todas");
            r.Value.Itens.Single(i => i.Codigo == "X2").Exclusao!.PodePedirLimpeza.Should().BeTrue();
            r.Value.Itens.Single(i => i.Codigo == "X1").Exclusao!.PodePedirLimpeza.Should().BeFalse("a issue já existe");

            Papeis(PapelAplicacao.Membro);
            r = await Listar("todas");
            r.Value.Itens.Single(i => i.Codigo == "X2").Exclusao!.PodePedirLimpeza.Should().BeFalse("sem ExcluirFatia");
        }

        [Fact]
        public async Task PodePedirLimpeza_e_falso_sem_workspace_cadastrado()
        {
            var semWorkspace = Alfa with { WorkspaceId = null, WorkspaceCaminho = null };
            _apps.ListarVisiveisAsync("sub-1", false, Arg.Any<CancellationToken>()).Returns([semWorkspace]);

            var r = await Listar("todas");

            r.Value.Itens.Single(i => i.Codigo == "X2").Exclusao!.PodePedirLimpeza.Should().BeFalse("sem workspace não há onde criar a issue");
        }

        [Fact]
        public async Task Fatia_excluida_nunca_aparece_na_aba_prontas()
        {
            var r = await Listar("prontas");

            r.Value.Itens.Select(i => i.Codigo).Should().Equal("P1", "P3");
        }

        [Fact]
        public async Task Pronta_sem_linha_com_flag_conhecido_e_fora_de_entrega_ganha_podeExcluir_para_o_Aprovador_de_negocio()
        {
            var r = await Listar("todas");

            r.Value.Itens.Single(i => i.Codigo == "P1").Permissoes.Should().Be(new PermissoesDaLiberacaoDto(false, true));
            r.Value.Itens.Single(i => i.Codigo == "P1").Exclusao.Should().BeNull();
        }

        [Fact]
        public async Task Pronta_em_entrega_aberta_ou_com_flag_desconhecido_ou_nao_pronta_nao_ganha_podeExcluir()
        {
            var r = await Listar("todas");

            r.Value.Itens.Single(i => i.Codigo == "P2").Permissoes.Should().BeNull();
            r.Value.Itens.Single(i => i.Codigo == "P3").Permissoes.Should().BeNull();
            r.Value.Itens.Single(i => i.Codigo == "A7").Permissoes.Should().BeNull();
        }

        [Fact]
        public async Task Sem_o_papel_de_excluir_a_pronta_nao_ganha_podeExcluir()
        {
            Papeis(PapelAplicacao.Membro);

            var r = await Listar("todas");

            r.Value.Itens.Single(i => i.Codigo == "P1").Permissoes.Should().BeNull();
        }

        [Fact]
        public async Task Mor_ganha_podeExcluir()
        {
            _autorizacao.ObterAcessoAsync(42L, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(true, []));

            var r = await Listar("todas");

            r.Value.Itens.Single(i => i.Codigo == "P1").Permissoes.Should().Be(new PermissoesDaLiberacaoDto(false, true));
        }

        [Fact]
        public async Task Com_E8_desligada_nao_ha_exclusao_nem_podeExcluir_e_a_fatia_excluida_segue_pronta()
        {
            _opcoesEntrega.E8Ligada.Returns(false);

            var r = await Listar("todas");

            r.Value.Itens.Should().OnlyContain(i => i.Exclusao == null && i.Permissoes == null);
            r.Value.Itens.Single(i => i.Codigo == "X1").Estado.Should().Be("pronta-para-entrega");
            await _query.DidNotReceive().ListarExclusoesAsync(Arg.Any<IReadOnlyList<Guid>>(), Arg.Any<CancellationToken>());
        }

        [Fact]
        public async Task A_consulta_de_exclusoes_e_uma_so_para_todas_as_aplicacoes()
        {
            await Listar("todas");

            await _query.Received(1).ListarExclusoesAsync(
                Arg.Is<IReadOnlyList<Guid>>(l => l.Single() == Alfa.Id), Arg.Any<CancellationToken>());
        }
    }
}
