using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas.Commands.Abrir;
using Esteira.Application.Entregas.Queries.Abertura;
using Esteira.Application.Fatias;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Fatias;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using MediatR;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas
{
    // E1a.3, critérios 4 a 9: a API resolve os códigos pelo Painel, valida e monta o AbrirEntregaCommand (o ComFlag vem do servidor).
    [Trait("Fatia", "E1a")]
    public class AberturaDeEntregaE1aTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private static readonly Guid ApiId = Guid.NewGuid();
        private static readonly Guid FrontId = Guid.NewGuid();
        private static readonly Guid NovaEntrega = Guid.NewGuid();

        private readonly IPainelAplicacaoQuery _apps = Substitute.For<IPainelAplicacaoQuery>();
        private readonly IPainelDeFatias _painel = Substitute.For<IPainelDeFatias>();
        private readonly IEntregasDasFatiasQuery _entregas = Substitute.For<IEntregasDasFatiasQuery>();
        private readonly IAberturaQuery _abertura = Substitute.For<IAberturaQuery>();
        private readonly IAcessoAplicacaoQuery _acesso = Substitute.For<IAcessoAplicacaoQuery>();
        private readonly IAutorizacaoAplicacao _autorizacao = Substitute.For<IAutorizacaoAplicacao>();
        private readonly IUsuarioAtual _usuario = Substitute.For<IUsuarioAtual>();
        private readonly IMediator _mediator = Substitute.For<IMediator>();

        private readonly AplicacaoNoPainel _app = new(
            Guid.NewGuid(), "Alfa", "ALF", "g", 10, "g/alfa-workspace",
            [new ProjetoNoPainel(RepositorioFatia.Api, 1, "g/alfa-api"), new ProjetoNoPainel(RepositorioFatia.Frontend, 2, "g/alfa-front")]);

        private readonly AplicacaoNoPainel _outra = new(
            Guid.NewGuid(), "Beta", "BET", "g", 11, "g/beta-workspace", [new ProjetoNoPainel(RepositorioFatia.Api, 3, "g/beta-api")]);

        public AberturaDeEntregaE1aTests()
        {
            _usuario.Id.Returns("sub-1");
            _apps.ListarVisiveisAsync("sub-1", false, Arg.Any<CancellationToken>()).Returns([_app, _outra]);
            _acesso.ResolverIdAsync(_app.Id, Arg.Any<CancellationToken>()).Returns(7);
            Papeis(PapelAplicacao.Membro);
            _entregas.ListarAsync(_app.Id, Arg.Any<CancellationToken>()).Returns(new Dictionary<string, Guid>());
            _abertura.ListarProjetosAsync(_app.Id, Arg.Any<CancellationToken>()).Returns(
            [
                new ProjetoDaAbertura(ApiId, "alfa-api", RepositorioFatia.Api, [], []),
                new ProjetoDaAbertura(FrontId, "alfa-front", RepositorioFatia.Frontend, [ApiId], []),
            ]);
            _mediator.Send(Arg.Any<AbrirEntregaCommand>(), Arg.Any<CancellationToken>()).Returns(Result<Guid>.Sucesso(NovaEntrega));
            _painel.ObterAsync(Arg.Any<IReadOnlyList<AplicacaoDoPainel>>(), Arg.Any<CancellationToken>())
                .Returns(ci => ci.Arg<IReadOnlyList<AplicacaoDoPainel>>().Select(a => new ResultadoDoPainel(
                    a.Chave, SituacaoDoPainel.Ok, a.Chave == _outra.Id.ToString() ? [Fatia("O1", EstadoDaFatia.ProntaParaEntrega)] : [],
                    DateTimeOffset.UtcNow, false, null)).ToList());
            Fatias(Fatia("A1", EstadoDaFatia.ProntaParaEntrega));
        }

        private void Papeis(params PapelAplicacao[] papeis)
            => _autorizacao.ObterAcessoAsync(7, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(false, papeis));

        private static FatiaLida Fatia(
            string codigo, EstadoDaFatia estado, RepositorioFatia[]? repos = null, bool flag = true,
            string[]? dependeDe = null, string status = "—", string? limpezaDe = null)
            => new(codigo, $"Título {codigo}", status, true, repos ?? [RepositorioFatia.Api], "baixo", true, $"specs/{codigo}.md", 7,
                new ResultadoDeEstado(estado, null, false, false), false, null, flag, dependeDe ?? [], limpezaDe);

        private void Fatias(params FatiaLida[] fatias)
            => _painel.ObterFrescoAsync(Arg.Any<AplicacaoDoPainel>(), Arg.Any<CancellationToken>()).Returns(
                new ResultadoDoPainel(_app.Id.ToString(), SituacaoDoPainel.Ok, fatias, DateTimeOffset.UtcNow, false, null));

        private static FluxoDaSelecao Fluxo(Guid projeto, string tipo, params string[] fatias) => new(projeto, tipo, fatias);

        private Task<Result<Guid>> Abrir(string? nome, params FluxoDaSelecao[] fluxos)
            => new AberturaDeEntrega(_apps, _painel, _entregas, _abertura, _acesso, _autorizacao, _usuario, _mediator)
                .AbrirAsync(_app.Id, nome, fluxos, Ct);

        private AbrirEntregaCommand? Enviado()
            => _mediator.ReceivedCalls().Select(c => c.GetArguments()[0]).OfType<AbrirEntregaCommand>().SingleOrDefault();

        private async Task<Erro> Recusa(Result<Guid> r)
        {
            await Task.CompletedTask;
            r.IsSuccess.Should().BeFalse();
            Enviado().Should().BeNull();
            return r.Errors[0];
        }

        [Fact]
        public async Task Selecao_valida_monta_o_command_com_nome_tipo_e_ComFlag_do_servidor()
        {
            Fatias(
                Fatia("A1", EstadoDaFatia.ProntaParaEntrega, [RepositorioFatia.Api, RepositorioFatia.Frontend], flag: false),
                Fatia("A2", EstadoDaFatia.ProntaParaEntrega, flag: true));

            var r = await Abrir("  Sprint 42 ", Fluxo(ApiId, "minor", "a1", "A2"), Fluxo(FrontId, "major", "A1"));

            r.IsSuccess.Should().BeTrue();
            r.Value.Should().Be(NovaEntrega);
            var cmd = Enviado()!;
            (cmd.AplicacaoId, cmd.Nome).Should().Be((_app.Id, "Sprint 42"));
            cmd.Fluxos.Should().HaveCount(2);
            cmd.Fluxos[0].ProjetoId.Should().Be(ApiId);
            cmd.Fluxos[0].TipoMudanca.Should().Be(TipoMudanca.Minor);
            cmd.Fluxos[0].Fatias.Select(f => (f.Codigo, f.ComFlag)).Should().Equal(("A1", false), ("A2", true));
            cmd.Fluxos[1].ProjetoId.Should().Be(FrontId);
            cmd.Fluxos[1].TipoMudanca.Should().Be(TipoMudanca.Major);
            cmd.Fluxos[1].Fatias.Select(f => (f.Codigo, f.ComFlag)).Should().Equal(("A1", false));
        }

        [Fact]
        public async Task Sem_papel_de_Membro_e_403_sem_permissao()
        {
            Papeis(PapelAplicacao.Analista);

            var e = await Recusa(await Abrir("N", Fluxo(ApiId, "minor", "A1")));

            (e.Code, e.Type).Should().Be(("entrega.sem-permissao", TipoErro.Forbidden));
        }

        [Fact]
        public async Task Sem_papel_nenhum_ou_fora_da_visao_e_404()
        {
            Papeis();
            var e = await Recusa(await Abrir("N", Fluxo(ApiId, "minor", "A1")));
            (e.Code, e.Type).Should().Be(("aplicacao.nao-encontrada", TipoErro.NotFound));

            _apps.ListarVisiveisAsync("sub-1", false, Arg.Any<CancellationToken>()).Returns([]);
            Papeis(PapelAplicacao.Membro);
            e = await Recusa(await Abrir("N", Fluxo(ApiId, "minor", "A1")));
            e.Type.Should().Be(TipoErro.NotFound);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("    ")]
        [InlineData("#81#")]
        public async Task Nome_vazio_ou_com_mais_de_80_caracteres_e_422(string? nome)
        {
            if (nome == "#81#") nome = new string('x', 81);

            var e = await Recusa(await Abrir(nome, Fluxo(ApiId, "minor", "A1")));

            (e.Code, e.Type).Should().Be(("entrega.nome-invalido", TipoErro.Failure));
        }

        [Fact]
        public async Task Nome_com_80_caracteres_depois_do_trim_passa()
        {
            var r = await Abrir($" {new string('x', 80)} ", Fluxo(ApiId, "minor", "A1"));

            r.IsSuccess.Should().BeTrue();
            Enviado()!.Nome.Should().HaveLength(80);
        }

        [Fact]
        public async Task Codigo_nulo_ou_em_branco_na_selecao_e_recusa_sem_excecao()
        {
            (await Recusa(await Abrir("N", new FluxoDaSelecao(ApiId, "minor", [null!])))).Code.Should().Be("entrega.fatia-inexistente");
            (await Recusa(await Abrir("N", new FluxoDaSelecao(ApiId, "minor", ["  "])))).Code.Should().Be("entrega.fatia-inexistente");
            (await Recusa(await Abrir("N", [null!]))).Code.Should().Be("entrega.sem-fatias");
        }

        [Fact]
        public async Task Sem_Fatia_e_entrega_sem_fatias()
        {
            (await Recusa(await Abrir("N"))).Code.Should().Be("entrega.sem-fatias");
            (await Recusa(await Abrir("N", Fluxo(ApiId, "minor")))).Code.Should().Be("entrega.sem-fatias");
        }

        [Fact]
        public async Task Codigo_que_nao_existe_diz_o_codigo()
        {
            var e = await Recusa(await Abrir("N", Fluxo(ApiId, "minor", "A1", "ZZ9")));

            (e.Code, e.Type).Should().Be(("entrega.fatia-inexistente", TipoErro.Failure));
            e.Message.Should().Contain("ZZ9");
        }

        [Fact]
        public async Task Fatia_que_nao_esta_pronta_diz_o_codigo()
        {
            Fatias(Fatia("A1", EstadoDaFatia.ProntaParaEntrega), Fatia("A2", EstadoDaFatia.EmRevisao));

            var e = await Recusa(await Abrir("N", Fluxo(ApiId, "minor", "A1", "A2")));

            e.Code.Should().Be("entrega.fatia-nao-pronta");
            e.Message.Should().Contain("A2");
        }

        [Fact]
        public async Task Codigo_de_outra_Aplicacao_diz_o_codigo()
        {
            var e = await Recusa(await Abrir("N", Fluxo(ApiId, "minor", "A1", "O1")));

            e.Code.Should().Be("entrega.fatia-de-outra-aplicacao");
            e.Message.Should().Contain("O1");
        }

        [Fact]
        public async Task Fatia_api_e_frontend_em_um_so_Fluxo_e_projeto_incompleto()
        {
            Fatias(Fatia("A1", EstadoDaFatia.ProntaParaEntrega, [RepositorioFatia.Api, RepositorioFatia.Frontend]));

            var e = await Recusa(await Abrir("N", Fluxo(ApiId, "minor", "A1")));

            e.Code.Should().Be("entrega.fatia-projeto-incompleto");
            e.Message.Should().Contain("A1");
        }

        [Fact]
        public async Task Fatia_posta_num_Projeto_que_ela_nao_toca_e_projeto_incompleto()
        {
            var e = await Recusa(await Abrir("N", Fluxo(ApiId, "minor", "A1"), Fluxo(FrontId, "minor", "A1")));

            e.Code.Should().Be("entrega.fatia-projeto-incompleto");
        }

        [Fact]
        public async Task Fatia_sem_flag_pronta_do_Projeto_tocado_e_fora_da_selecao_e_obrigatoria()
        {
            Fatias(
                Fatia("A1", EstadoDaFatia.ProntaParaEntrega),
                Fatia("A2", EstadoDaFatia.ProntaParaEntrega, flag: false),
                Fatia("A3", EstadoDaFatia.ProntaParaEntrega, [RepositorioFatia.Frontend], flag: false));

            var e = await Recusa(await Abrir("N", Fluxo(ApiId, "minor", "A1")));

            e.Code.Should().Be("entrega.fatia-sem-flag-obrigatoria");
            e.Message.Should().Contain("A2").And.NotContain("A3");
        }

        [Fact]
        public async Task Fatia_sem_flag_obrigatoria_selecionada_ou_ja_em_Entrega_nao_recusa()
        {
            Fatias(
                Fatia("A1", EstadoDaFatia.ProntaParaEntrega),
                Fatia("A2", EstadoDaFatia.ProntaParaEntrega, flag: false),
                Fatia("A3", EstadoDaFatia.ProntaParaEntrega, flag: false));
            _entregas.ListarAsync(_app.Id, Arg.Any<CancellationToken>()).Returns(new Dictionary<string, Guid> { ["A3"] = Guid.NewGuid() });

            var r = await Abrir("N", Fluxo(ApiId, "minor", "A1", "A2"));

            r.IsSuccess.Should().BeTrue();
        }

        // E1a.4, critério 10.
        [Theory]
        [InlineData(EstadoDaFatia.EmRevisao)]
        [InlineData(EstadoDaFatia.Planejada)]
        public async Task Dependencia_que_nao_esta_pronta_nem_em_Entrega_nem_feita_recusa_dizendo_qual(EstadoDaFatia estadoDaDependencia)
        {
            Fatias(
                Fatia("A1", EstadoDaFatia.ProntaParaEntrega, dependeDe: ["A0"]),
                Fatia("A0", estadoDaDependencia));

            var e = await Recusa(await Abrir("N", Fluxo(ApiId, "minor", "A1")));

            e.Code.Should().Be("entrega.dependencia-ausente");
            e.Message.Should().Contain("A1").And.Contain("A0");
        }

        [Fact]
        public async Task Dependencia_que_nao_existe_no_mapa_tambem_recusa()
        {
            Fatias(Fatia("A1", EstadoDaFatia.ProntaParaEntrega, dependeDe: ["Z9"]));

            var e = await Recusa(await Abrir("N", Fluxo(ApiId, "minor", "A1")));

            e.Code.Should().Be("entrega.dependencia-ausente");
            e.Message.Should().Contain("Z9");
        }

        [Fact]
        public async Task Dependencia_pronta_na_selecao_em_Entrega_ou_feita_nao_recusa()
        {
            Fatias(
                Fatia("A1", EstadoDaFatia.ProntaParaEntrega, dependeDe: ["A0", "A2", "A3", "A4"]),
                Fatia("A0", EstadoDaFatia.ProntaParaEntrega, [RepositorioFatia.Frontend]),
                Fatia("A2", EstadoDaFatia.ProntaParaEntrega),
                Fatia("A3", EstadoDaFatia.EmRevisao),
                Fatia("A4", EstadoDaFatia.ProntaParaEntrega, [RepositorioFatia.Frontend], status: "feito"));
            _entregas.ListarAsync(_app.Id, Arg.Any<CancellationToken>()).Returns(new Dictionary<string, Guid> { ["A3"] = Guid.NewGuid() });

            var r = await Abrir("N", Fluxo(ApiId, "minor", "A1", "A2"));

            r.IsSuccess.Should().BeTrue();
        }

        // E1a.4, critério 11.
        [Fact]
        public async Task Projeto_com_limpeza_pendente_de_Fatia_sem_flag_recusa()
        {
            Fatias(
                Fatia("A1", EstadoDaFatia.ProntaParaEntrega),
                Fatia("B1", EstadoDaFatia.ProntaParaEntrega, flag: false),
                Fatia("B1-L", EstadoDaFatia.Planejada, limpezaDe: "B1"));
            _entregas.ListarAsync(_app.Id, Arg.Any<CancellationToken>()).Returns(new Dictionary<string, Guid> { ["B1"] = Guid.NewGuid() });

            var e = await Recusa(await Abrir("N", Fluxo(ApiId, "minor", "A1")));

            e.Code.Should().Be("entrega.projeto-com-limpeza-pendente");
            e.Message.Should().Contain("B1-L");
        }

        [Fact]
        public async Task Selecionar_a_propria_limpeza_abre_sem_recusa_de_limpeza()
        {
            Fatias(
                Fatia("B1", EstadoDaFatia.EmRevisao, flag: false),
                Fatia("B1-L", EstadoDaFatia.ProntaParaEntrega, limpezaDe: "B1"));

            var r = await Abrir("N", Fluxo(ApiId, "minor", "B1-L"));

            r.IsSuccess.Should().BeTrue();
        }

        [Fact]
        public async Task Limpeza_pendente_de_outra_Fatia_sem_flag_continua_bloqueando_ao_selecionar_outra_limpeza()
        {
            Fatias(
                Fatia("B1-L", EstadoDaFatia.ProntaParaEntrega, limpezaDe: "B1"),
                Fatia("B1", EstadoDaFatia.ProntaParaEntrega, flag: false, status: "feito"),
                Fatia("C1", EstadoDaFatia.ProntaParaEntrega, flag: false),
                Fatia("C1-L", EstadoDaFatia.Planejada, limpezaDe: "C1"));
            _entregas.ListarAsync(_app.Id, Arg.Any<CancellationToken>()).Returns(new Dictionary<string, Guid> { ["C1"] = Guid.NewGuid() });

            var e = await Recusa(await Abrir("N", Fluxo(ApiId, "minor", "B1-L")));

            e.Code.Should().Be("entrega.projeto-com-limpeza-pendente");
            e.Message.Should().Contain("C1-L");
        }

        [Fact]
        public async Task Limpeza_pendente_de_Fatia_com_flag_desconhecido_bloqueia()
        {
            Fatias(
                Fatia("A1", EstadoDaFatia.ProntaParaEntrega),
                Fatia("B1", EstadoDaFatia.ProntaParaEntrega) with { FlagConhecido = false },
                Fatia("B1-L", EstadoDaFatia.Planejada, limpezaDe: "B1"));
            _entregas.ListarAsync(_app.Id, Arg.Any<CancellationToken>()).Returns(new Dictionary<string, Guid> { ["B1"] = Guid.NewGuid() });

            var e = await Recusa(await Abrir("N", Fluxo(ApiId, "minor", "A1")));

            e.Code.Should().Be("entrega.projeto-com-limpeza-pendente");
        }

        [Fact]
        public async Task Limpeza_de_Fatia_com_flag_feita_ou_de_outro_Projeto_nao_recusa()
        {
            Fatias(
                Fatia("A1", EstadoDaFatia.ProntaParaEntrega),
                Fatia("B1", EstadoDaFatia.ProntaParaEntrega, flag: true),
                Fatia("B1-L", EstadoDaFatia.Planejada, limpezaDe: "B1"),
                Fatia("C1", EstadoDaFatia.ProntaParaEntrega, flag: false),
                Fatia("C1-L", EstadoDaFatia.ProntaParaEntrega, status: "feito", limpezaDe: "C1"),
                Fatia("D1", EstadoDaFatia.ProntaParaEntrega, [RepositorioFatia.Frontend], flag: false),
                Fatia("D1-L", EstadoDaFatia.Planejada, [RepositorioFatia.Frontend], limpezaDe: "D1"));
            _entregas.ListarAsync(_app.Id, Arg.Any<CancellationToken>()).Returns(new Dictionary<string, Guid>
            {
                ["C1"] = Guid.NewGuid(), ["D1"] = Guid.NewGuid(),
            });

            var r = await Abrir("N", Fluxo(ApiId, "minor", "A1"));

            r.IsSuccess.Should().BeTrue();
        }

        // E1a.4, critério 12.
        [Fact]
        public async Task Fatia_ja_em_Entrega_aberta_e_409_fatia_em_entrega()
        {
            Fatias(Fatia("A1", EstadoDaFatia.ProntaParaEntrega), Fatia("A2", EstadoDaFatia.ProntaParaEntrega));
            _entregas.ListarAsync(_app.Id, Arg.Any<CancellationToken>()).Returns(new Dictionary<string, Guid> { ["A2"] = Guid.NewGuid() });

            var e = await Recusa(await Abrir("N", Fluxo(ApiId, "minor", "A1", "a2")));

            (e.Code, e.Type).Should().Be(("entrega.fatia-em-entrega", TipoErro.Conflict));
            e.Message.Should().Contain("A2");
        }

        // E1a.4, critério 16: o command pede a reserva (bloqueio da Aplicação + rechecagem) dentro da transação dele.
        [Fact]
        public async Task A_abertura_pede_a_reserva_das_Fatias_no_command()
        {
            await Abrir("N", Fluxo(ApiId, "minor", "A1"));

            Enviado()!.ReservarFatias.Should().BeTrue();
        }

        [Fact]
        public async Task Tipo_da_mudanca_invalido_e_recusado_e_o_erro_do_command_volta_como_esta()
        {
            (await Recusa(await Abrir("N", Fluxo(ApiId, "patch", "A1")))).Code.Should().Be("fluxo.tipo-invalido");

            _mediator.Send(Arg.Any<AbrirEntregaCommand>(), Arg.Any<CancellationToken>())
                .Returns(Result<Guid>.Falha(new Erro("entrega.main-vermelha", "vermelha", TipoErro.Conflict)));
            var r = await Abrir("N", Fluxo(ApiId, "minor", "A1"));
            r.Errors[0].Code.Should().Be("entrega.main-vermelha");
        }

        [Theory]
        [InlineData("minor,major")]
        [InlineData("1")]
        [InlineData("0")]
        [InlineData("minor, major")]
        [InlineData("")]
        public async Task Tipo_da_mudanca_so_aceita_exatamente_minor_ou_major(string tipo)
        {
            (await Recusa(await Abrir("N", Fluxo(ApiId, tipo, "A1")))).Code.Should().Be("fluxo.tipo-invalido");
        }

        [Theory]
        [InlineData("MAJOR")]
        [InlineData(" Minor ")]
        public async Task Tipo_da_mudanca_ignora_caixa_e_espacos_nas_pontas(string tipo)
        {
            var r = await Abrir("N", Fluxo(ApiId, tipo, "A1"));

            r.IsSuccess.Should().BeTrue();
        }

        [Fact]
        public async Task Mapa_com_o_mesmo_codigo_duas_vezes_nao_da_excecao_e_a_primeira_linha_vence()
        {
            Fatias(Fatia("A1", EstadoDaFatia.ProntaParaEntrega), Fatia("a1", EstadoDaFatia.Planejada), Fatia("A1", EstadoDaFatia.Planejada));

            var r = await Abrir("N", Fluxo(ApiId, "minor", "A1"));

            r.IsSuccess.Should().BeTrue(because: string.Join(",", r.Errors.Select(e => e.Code)));
        }

        [Fact]
        public async Task Fatia_selecionada_com_flag_desconhecido_e_recusada()
        {
            Fatias(FatiaDesconhecida("A1", EstadoDaFatia.ProntaParaEntrega));

            var e = await Recusa(await Abrir("N", Fluxo(ApiId, "minor", "A1")));

            e.Code.Should().Be("entrega.flag-desconhecido");
            e.Message.Should().Contain("A1");
        }

        [Fact]
        public async Task Pronta_de_Projeto_tocado_com_flag_desconhecido_fora_da_selecao_recusa()
        {
            Fatias(Fatia("A1", EstadoDaFatia.ProntaParaEntrega), FatiaDesconhecida("A2", EstadoDaFatia.ProntaParaEntrega));

            var e = await Recusa(await Abrir("N", Fluxo(ApiId, "minor", "A1")));

            e.Code.Should().Be("entrega.flag-desconhecido");
            e.Message.Should().Contain("A2");
        }

        [Fact]
        public async Task Flag_desconhecido_em_Fatia_ja_em_Entrega_ou_de_Projeto_nao_tocado_nao_recusa()
        {
            Fatias(
                Fatia("A1", EstadoDaFatia.ProntaParaEntrega),
                FatiaDesconhecida("A2", EstadoDaFatia.ProntaParaEntrega),
                FatiaDesconhecida("A3", EstadoDaFatia.ProntaParaEntrega, [RepositorioFatia.Frontend]));
            _entregas.ListarAsync(_app.Id, Arg.Any<CancellationToken>()).Returns(new Dictionary<string, Guid> { ["A2"] = Guid.NewGuid() });

            var r = await Abrir("N", Fluxo(ApiId, "minor", "A1"));

            r.IsSuccess.Should().BeTrue();
        }

        [Fact]
        public async Task Fatia_legada_sem_caminho_de_spec_segue_com_flag_conhecido_e_passa()
        {
            Fatias(Fatia("A1", EstadoDaFatia.ProntaParaEntrega) with { CaminhoSpec = null, SpecDisponivel = false });

            var r = await Abrir("N", Fluxo(ApiId, "minor", "A1"));

            r.IsSuccess.Should().BeTrue();
            Enviado()!.Fluxos[0].Fatias.Single().ComFlag.Should().BeTrue();
        }

        private static FatiaLida FatiaDesconhecida(string codigo, EstadoDaFatia estado, RepositorioFatia[]? repos = null)
            => Fatia(codigo, estado, repos) with { FlagConhecido = false };
    }
}
