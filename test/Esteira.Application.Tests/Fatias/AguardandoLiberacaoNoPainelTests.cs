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
using Esteira.Domain.Entregas;
using NSubstitute;

namespace Esteira.Application.Tests.Fatias
{
    // E7b.5, critérios 1, 2 e 18: sobreposição da LiberacaoDaFatia (banco) ao instantâneo do Painel, abas e permissões.
    [Trait("Fatia", "E7b")]
    public class AguardandoLiberacaoNoPainelTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private sealed class RelogioFixo(DateTimeOffset agora) : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => agora;
        }

        private static readonly DateTimeOffset Agora = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);
        private static readonly Guid Entrega = Guid.NewGuid();

        private readonly IPainelAplicacaoQuery _apps = Substitute.For<IPainelAplicacaoQuery>();
        private readonly IPainelDeFatias _painel = Substitute.For<IPainelDeFatias>();
        private readonly IUsuarioAtual _usuario = Substitute.For<IUsuarioAtual>();
        private readonly IOpcoesDaOrquestracao _opcoes = Substitute.For<IOpcoesDaOrquestracao>();
        private readonly ILiberacoesDoPainelQuery _query = Substitute.For<ILiberacoesDoPainelQuery>();
        private readonly IAcessoAplicacaoQuery _acesso = Substitute.For<IAcessoAplicacaoQuery>();
        private readonly IAutorizacaoAplicacao _autorizacao = Substitute.For<IAutorizacaoAplicacao>();

        private static readonly AplicacaoNoPainel Alfa = new(
            Guid.NewGuid(), "Alfa", "ALF", "g/alfa", 10, "g/alfa/ws", [new ProjetoNoPainel(RepositorioFatia.Api, 1, "g/alfa/api", 100)]);

        private static FatiaLida Fatia(string codigo, EstadoDaFatia estado) => new(
            codigo, $"Título {codigo}", "feito", true, [RepositorioFatia.Api], "baixo", true, $"specs/{codigo}.md", 7,
            new ResultadoDeEstado(estado, null, false, false), false);

        private static LiberacaoNoPainel Linha(string codigo, EstadoLiberacao estado, int diasAtras = 3, bool depois = false,
            string? excluidaPor = null, string? motivo = null, bool semFlag = false, bool entregaDecidida = true)
            => new(codigo, estado, semFlag, Agora.UtcDateTime.AddDays(-diasAtras).AddHours(-5), depois, "Bia", excluidaPor, motivo, Entrega, entregaDecidida);

        public AguardandoLiberacaoNoPainelTests()
        {
            _usuario.Id.Returns("sub-1");
            _apps.ListarVisiveisAsync("sub-1", false, Arg.Any<CancellationToken>()).Returns([Alfa]);
            _painel.ObterAsync(Arg.Any<IReadOnlyList<AplicacaoDoPainel>>(), Arg.Any<CancellationToken>()).Returns(ci =>
                (IReadOnlyList<ResultadoDoPainel>)ci.Arg<IReadOnlyList<AplicacaoDoPainel>>().Select(e => new ResultadoDoPainel(
                    e.Chave, SituacaoDoPainel.Ok,
                    [
                        Fatia("A1", EstadoDaFatia.ProntaParaEntrega), // aguardando
                        Fatia("A2", EstadoDaFatia.ProntaParaEntrega), // liberando
                        Fatia("A3", EstadoDaFatia.ProntaParaEntrega), // liberada
                        Fatia("A4", EstadoDaFatia.ProntaParaEntrega), // falha-ao-liberar
                        Fatia("A5", EstadoDaFatia.ProntaParaEntrega), // excluida
                        Fatia("A6", EstadoDaFatia.ProntaParaEntrega), // sem linha
                        Fatia("A7", EstadoDaFatia.EmExecucao),
                    ], Agora, false, null)).ToList());

            _opcoes.E7bLigada.Returns(true);
            _acesso.ResolverIdAsync(Alfa.Id, Arg.Any<CancellationToken>()).Returns(42L);
            Papeis(PapelAplicacao.AprovadorNegocio);
            _query.ListarAsync(Arg.Any<IReadOnlyList<Guid>>(), Arg.Any<CancellationToken>()).Returns(new Dictionary<Guid, IReadOnlyList<LiberacaoNoPainel>>
            {
                [Alfa.Id] =
                [
                    Linha("A1", EstadoLiberacao.Aguardando, diasAtras: 3),
                    Linha("A2", EstadoLiberacao.Liberando, depois: true),
                    Linha("A3", EstadoLiberacao.Liberada, depois: true),
                    Linha("A4", EstadoLiberacao.FalhaAoLiberar, depois: true),
                    Linha("A5", EstadoLiberacao.Excluida, excluidaPor: "Caio", motivo: "Não vamos mais usar"),
                ],
            });
        }

        private void Papeis(params PapelAplicacao[] papeis)
            => _autorizacao.ObterAcessoAsync(42L, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(false, papeis));

        private Task<Esteira.Domain.Common.Resultados.Result<PainelListaDto>> Listar(string? aba)
            => new ListarFatiasHandler(_apps, _painel, _usuario, null,
                    new SobreposicaoDaLiberacao(_opcoes, _query, _acesso, _autorizacao, new RelogioFixo(Agora)))
                .Handle(new ListarFatiasQuery(new PaginacaoDto { TamanhoPagina = 100 }, aba, null, null, null), Ct);

        private static string[] Codigos(Esteira.Domain.Common.Resultados.Result<PainelListaDto> r) => r.Value.Itens.Select(i => i.Codigo).ToArray();

        [Fact]
        public async Task Aba_aguardando_traz_so_a_fatia_aguardando_com_idade_em_dias_inteiros_e_a_entrega_de_origem()
        {
            var r = await Listar("aguardando");

            r.IsSuccess.Should().BeTrue();
            var item = r.Value.Itens.Should().ContainSingle().Which;
            item.Codigo.Should().Be("A1");
            item.Estado.Should().Be("aguardando-liberacao");
            item.Liberacao.Should().NotBeNull();
            item.Liberacao!.Estado.Should().Be("aguardando");
            item.Liberacao.IdadeDias.Should().Be(3);
            item.Liberacao.EntregaId.Should().Be(Entrega);
            item.Liberacao.LiberadaDepois.Should().BeFalse();
            item.Liberacao.DecididaPor.Should().Be("Bia");
        }

        [Fact]
        public async Task Prontas_nao_traz_mais_fatia_que_tem_liberacao_e_mantem_a_sem_linha()
        {
            var r = await Listar("prontas");

            Codigos(r).Should().Equal("A6");
            r.Value.Itens.Single().Liberacao.Should().BeNull();
            r.Value.Itens.Single().Permissoes.Should().BeNull();
        }

        [Fact]
        public async Task Aba_liberadas_traz_liberando_liberada_e_falha_ao_liberar_como_liberada()
        {
            var r = await Listar("liberadas");

            Codigos(r).Should().BeEquivalentTo("A2", "A3", "A4");
            r.Value.Itens.Should().OnlyContain(i => i.Estado == "liberada");
            r.Value.Itens.Select(i => i.Liberacao!.Estado).Should().BeEquivalentTo("liberando", "liberada", "falha-ao-liberar");
            r.Value.Itens.Should().OnlyContain(i => i.Liberacao!.LiberadaDepois);
        }

        [Fact]
        public async Task Todas_inclui_a_excluida_com_quem_excluiu_e_o_motivo()
        {
            var r = await Listar("todas");

            Codigos(r).Should().BeEquivalentTo("A1", "A2", "A3", "A4", "A5", "A6", "A7");
            var excluida = r.Value.Itens.Single(i => i.Codigo == "A5");
            excluida.Estado.Should().Be("excluida");
            excluida.Liberacao!.ExcluidaPor.Should().Be("Caio");
            excluida.Liberacao.MotivoExclusao.Should().Be("Não vamos mais usar");
            excluida.Permissoes.Should().Be(new PermissoesDaLiberacaoDto(false, false));
        }

        [Fact]
        public async Task Fatia_sem_linha_mantem_o_estado_lido_do_gitlab_e_andamento_nao_muda()
        {
            var todas = await Listar("todas");
            todas.Value.Itens.Single(i => i.Codigo == "A6").Estado.Should().Be("pronta-para-entrega");
            todas.Value.Itens.Single(i => i.Codigo == "A7").Liberacao.Should().BeNull();

            var andamento = await Listar(null);
            Codigos(andamento).Should().Equal("A7");
        }

        [Fact]
        public async Task Flag_desligada_abas_novas_sao_invalidas_e_nada_e_sobreposto()
        {
            _opcoes.E7bLigada.Returns(false);

            (await Listar("aguardando")).Errors.Should().ContainSingle().Which.Code.Should().Be("painel.aba-invalida");
            (await Listar("liberadas")).Errors.Should().ContainSingle().Which.Code.Should().Be("painel.aba-invalida");

            var prontas = await Listar("prontas");
            Codigos(prontas).Should().BeEquivalentTo("A1", "A2", "A3", "A4", "A5", "A6");
            prontas.Value.Itens.Should().OnlyContain(i => i.Estado == "pronta-para-entrega" && i.Liberacao == null && i.Permissoes == null);
            await _query.DidNotReceiveWithAnyArgs().ListarAsync(default!, default);
        }

        [Fact]
        public async Task Aba_invalida_continua_com_o_mesmo_erro()
        {
            (await Listar("xpto")).Errors.Should().ContainSingle().Which.Code.Should().Be("painel.aba-invalida");
        }

        [Fact]
        public async Task Aprovador_de_negocio_pode_liberar_e_excluir_so_na_fatia_aguardando()
        {
            var r = await Listar("todas");

            r.Value.Itens.Single(i => i.Codigo == "A1").Permissoes.Should().Be(new PermissoesDaLiberacaoDto(true, true));
            r.Value.Itens.Single(i => i.Codigo == "A3").Permissoes.Should().Be(new PermissoesDaLiberacaoDto(false, false));
        }

        [Fact]
        public async Task Entrega_de_origem_sem_decisao_mantem_o_estado_aguardando_mas_sem_poder_liberar_nem_excluir()
        {
            Papeis(PapelAplicacao.AprovadorNegocio);
            _query.ListarAsync(Arg.Any<IReadOnlyList<Guid>>(), Arg.Any<CancellationToken>()).Returns(new Dictionary<Guid, IReadOnlyList<LiberacaoNoPainel>>
            {
                [Alfa.Id] = [Linha("A1", EstadoLiberacao.Aguardando, entregaDecidida: false)],
            });

            var r = await Listar("aguardando");

            var item = r.Value.Itens.Should().ContainSingle().Which;
            item.Estado.Should().Be("aguardando-liberacao");
            item.Permissoes.Should().Be(new PermissoesDaLiberacaoDto(false, false));
        }

        [Fact]
        public async Task Papel_sem_a_operacao_nao_pode_liberar_nem_excluir()
        {
            Papeis(PapelAplicacao.Membro);

            var r = await Listar("aguardando");

            r.Value.Itens.Single().Permissoes.Should().Be(new PermissoesDaLiberacaoDto(false, false));
        }

        [Fact]
        public async Task Falha_ao_liberar_com_papel_habilita_podeLiberar_para_os_gestos_de_falha_mas_nao_excluir()
        {
            var r = await Listar("todas");

            r.Value.Itens.Single(i => i.Codigo == "A4").Permissoes.Should().Be(new PermissoesDaLiberacaoDto(true, false));
        }

        [Fact]
        public async Task Falha_ao_liberar_sem_papel_nao_habilita_nada()
        {
            Papeis(PapelAplicacao.Membro);

            var r = await Listar("todas");

            r.Value.Itens.Single(i => i.Codigo == "A4").Permissoes.Should().Be(new PermissoesDaLiberacaoDto(false, false));
        }

        [Fact]
        public async Task Liberando_e_liberada_com_papel_continuam_sem_permissao()
        {
            var r = await Listar("todas");

            r.Value.Itens.Single(i => i.Codigo == "A2").Permissoes.Should().Be(new PermissoesDaLiberacaoDto(false, false));
            r.Value.Itens.Single(i => i.Codigo == "A3").Permissoes.Should().Be(new PermissoesDaLiberacaoDto(false, false));
        }

        [Fact]
        public async Task Mor_pode_liberar_e_excluir()
        {
            _autorizacao.ObterAcessoAsync(42L, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(true, []));

            var r = await Listar("aguardando");

            r.Value.Itens.Single().Permissoes.Should().Be(new PermissoesDaLiberacaoDto(true, true));
        }

        [Fact]
        public async Task Uma_consulta_para_todas_as_aplicacoes_nunca_uma_por_fatia()
        {
            await Listar("todas");

            await _query.Received(1).ListarAsync(Arg.Any<IReadOnlyList<Guid>>(), Arg.Any<CancellationToken>());
        }

        [Fact]
        public async Task Motivo_e_nome_saem_cortados_e_como_dado()
        {
            _query.ListarAsync(Arg.Any<IReadOnlyList<Guid>>(), Arg.Any<CancellationToken>()).Returns(new Dictionary<Guid, IReadOnlyList<LiberacaoNoPainel>>
            {
                [Alfa.Id] = [Linha("A5", EstadoLiberacao.Excluida, excluidaPor: "<b>Caio</b>", motivo: new string('x', 3000))],
            });

            var r = await Listar("todas");

            var l = r.Value.Itens.Single(i => i.Codigo == "A5").Liberacao!;
            l.MotivoExclusao!.Length.Should().BeLessThanOrEqualTo(2000);
            l.ExcluidaPor.Should().Be("<b>Caio</b>");
        }
    }
}
