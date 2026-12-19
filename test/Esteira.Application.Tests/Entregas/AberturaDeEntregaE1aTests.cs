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

        private static FatiaLida Fatia(string codigo, EstadoDaFatia estado, RepositorioFatia[]? repos = null, bool flag = true)
            => new(codigo, $"Título {codigo}", "—", true, repos ?? [RepositorioFatia.Api], "baixo", true, $"specs/{codigo}.md", 7,
                new ResultadoDeEstado(estado, null, false, false), false, null, flag, [], null);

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

        [Fact]
        public async Task Tipo_da_mudanca_invalido_e_recusado_e_o_erro_do_command_volta_como_esta()
        {
            (await Recusa(await Abrir("N", Fluxo(ApiId, "patch", "A1")))).Code.Should().Be("fluxo.tipo-invalido");

            _mediator.Send(Arg.Any<AbrirEntregaCommand>(), Arg.Any<CancellationToken>())
                .Returns(Result<Guid>.Falha(new Erro("entrega.main-vermelha", "vermelha", TipoErro.Conflict)));
            var r = await Abrir("N", Fluxo(ApiId, "minor", "A1"));
            r.Errors[0].Code.Should().Be("entrega.main-vermelha");
        }
    }
}
