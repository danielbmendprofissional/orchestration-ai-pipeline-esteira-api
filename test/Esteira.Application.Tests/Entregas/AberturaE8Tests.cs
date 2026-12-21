using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Commands.Abrir;
using Esteira.Application.Entregas.Liberacao;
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
    // E8.4, critérios 4, 8 e 9: a Fatia com FatiaExcluida não é Pronta na Abertura, e a exclusão sem flag trava o Projeto até a linha <código>-L ficar feito.
    [Trait("Fatia", "E8")]
    public class AberturaE8Tests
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
        private readonly IOpcoesDaEntrega _opcoes = Substitute.For<IOpcoesDaEntrega>();

        private readonly AplicacaoNoPainel _app = new(
            Guid.NewGuid(), "Alfa", "ALF", "g", 10, "g/alfa-workspace",
            [new ProjetoNoPainel(RepositorioFatia.Api, 1, "g/alfa-api"), new ProjetoNoPainel(RepositorioFatia.Frontend, 2, "g/alfa-front")]);

        public AberturaE8Tests()
        {
            _opcoes.E8Ligada.Returns(true);
            _usuario.Id.Returns("sub-1");
            _apps.ListarVisiveisAsync("sub-1", false, Arg.Any<CancellationToken>()).Returns([_app]);
            _acesso.ResolverIdAsync(_app.Id, Arg.Any<CancellationToken>()).Returns(7);
            _autorizacao.ObterAcessoAsync(7, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(false, [PapelAplicacao.Membro]));
            _entregas.ListarAsync(_app.Id, Arg.Any<CancellationToken>()).Returns(new Dictionary<string, Guid>());
            _abertura.ListarProjetosAsync(_app.Id, Arg.Any<CancellationToken>()).Returns(
            [
                new ProjetoDaAbertura(ApiId, "alfa-api", RepositorioFatia.Api, [], []),
                new ProjetoDaAbertura(FrontId, "alfa-front", RepositorioFatia.Frontend, [ApiId], []),
            ]);
            _mediator.Send(Arg.Any<AbrirEntregaCommand>(), Arg.Any<CancellationToken>()).Returns(Result<Guid>.Sucesso(NovaEntrega));
            Excluidas([Excl("X1", true, 33)]);
            Fatias(
                Fatia("X1", EstadoDaFatia.ProntaParaEntrega, flag: false),
                Fatia("A1", EstadoDaFatia.ProntaParaEntrega),
                Fatia("F1", EstadoDaFatia.ProntaParaEntrega, [RepositorioFatia.Frontend]));
        }

        private static FatiaLida Fatia(string codigo, EstadoDaFatia estado, RepositorioFatia[]? repos = null, bool flag = true, string status = "—", string? limpezaDe = null)
            => new(codigo, $"Título {codigo}", status, true, repos ?? [RepositorioFatia.Api], "baixo", true, $"specs/{codigo}.md", 7,
                new ResultadoDeEstado(estado, null, false, false), false, null, flag, [], limpezaDe);

        private void Fatias(params FatiaLida[] fatias)
        {
            var resultado = new ResultadoDoPainel(_app.Id.ToString(), SituacaoDoPainel.Ok, fatias, DateTimeOffset.UtcNow, false, null);
            _painel.ObterFrescoAsync(Arg.Any<AplicacaoDoPainel>(), Arg.Any<CancellationToken>()).Returns(resultado);
            _painel.ObterAsync(Arg.Any<AplicacaoDoPainel>(), Arg.Any<CancellationToken>()).Returns(resultado);
        }

        private static FatiaExcluidaEntity Excl(string codigo, bool semFlag, long? issue)
        {
            var x = FatiaExcluidaEntity.Excluir(7, codigo, semFlag, "sub-9", "Caio", "Não vamos mais usar", DateTime.UtcNow).Value;
            if (issue is { } n)
                x.RegistrarIssueDeLimpeza(n);
            return x;
        }

        private void Excluidas(IReadOnlyList<FatiaExcluidaEntity> lista)
            => _abertura.ListarFatiasExcluidasAsync(_app.Id, Arg.Any<CancellationToken>()).Returns(lista);

        private Task<Result<Guid>> Abrir(params FluxoDaSelecao[] fluxos)
            => new AberturaDeEntrega(_apps, _painel, _entregas, _abertura, _acesso, _autorizacao, _usuario, _mediator, _opcoes)
                .AbrirAsync(_app.Id, "Sprint", fluxos, Ct);

        private Task<Result<AberturaDto>> Obter()
            => new ObterAberturaHandler(_apps, _painel, _entregas, _abertura, _acesso, _autorizacao, _usuario, null, _opcoes)
                .Handle(new ObterAberturaQuery(_app.Id), Ct);

        private static FluxoDaSelecao Fluxo(Guid projeto, params string[] fatias) => new(projeto, "minor", fatias);

        private static void RecusadaCom(Result<Guid> r, string codigo)
        {
            r.IsSuccess.Should().BeFalse();
            r.Errors[0].Code.Should().Be(codigo);
        }

        // ---- escrita (AberturaDeEntrega)

        [Fact]
        public async Task Selecionar_a_fatia_excluida_e_recusado_como_nao_pronta()
        {
            RecusadaCom(await Abrir(Fluxo(ApiId, "X1", "A1")), "entrega.fatia-nao-pronta");
        }

        [Fact]
        public async Task Exclusao_sem_flag_sem_linha_L_recusa_a_abertura_que_toca_o_projeto_dizendo_a_fatia_e_o_link_da_issue()
        {
            var r = await Abrir(Fluxo(ApiId, "A1"));

            RecusadaCom(r, "entrega.projeto-com-limpeza-pendente");
            r.Errors[0].Message.Should().Contain("X1").And.Contain("/g/alfa-workspace/-/issues/33");
            await _mediator.DidNotReceive().Send(Arg.Any<AbrirEntregaCommand>(), Arg.Any<CancellationToken>());
        }

        [Fact]
        public async Task Exclusao_sem_flag_com_linha_L_pendente_recusa_a_abertura_que_toca_o_projeto()
        {
            Fatias(
                Fatia("X1", EstadoDaFatia.ProntaParaEntrega, flag: false), Fatia("A1", EstadoDaFatia.ProntaParaEntrega),
                Fatia("X1-L", EstadoDaFatia.ComSpec, status: "em-andamento", limpezaDe: "X1"));

            RecusadaCom(await Abrir(Fluxo(ApiId, "A1")), "entrega.projeto-com-limpeza-pendente");
        }

        [Fact]
        public async Task Abertura_que_nao_toca_o_projeto_da_exclusao_sem_flag_abre_normalmente()
        {
            var r = await Abrir(Fluxo(FrontId, "F1"));

            r.IsSuccess.Should().BeTrue();
            r.Value.Should().Be(NovaEntrega);
        }

        [Fact]
        public async Task Linha_L_feito_destrava_a_abertura_e_a_fatia_sem_flag_excluida_nao_e_obrigatoria_na_selecao()
        {
            // X1 (sem flag, ainda Pronta no mapa, Api) não precisa ir junto: a exclusão a tirou da seleção obrigatória.
            Fatias(
                Fatia("X1", EstadoDaFatia.ProntaParaEntrega, flag: false), Fatia("A1", EstadoDaFatia.ProntaParaEntrega),
                Fatia("X1-L", EstadoDaFatia.ProntaParaEntrega, status: "feito", limpezaDe: "X1"));

            var r = await Abrir(Fluxo(ApiId, "A1"));

            r.IsSuccess.Should().BeTrue();
        }

        [Fact]
        public async Task Exclusao_com_flag_nunca_bloqueia_a_abertura()
        {
            Excluidas([Excl("X1", false, 33)]);
            Fatias(Fatia("X1", EstadoDaFatia.ProntaParaEntrega, flag: true), Fatia("A1", EstadoDaFatia.ProntaParaEntrega));

            var r = await Abrir(Fluxo(ApiId, "A1"));

            r.IsSuccess.Should().BeTrue();
        }

        [Fact]
        public async Task Com_E8_desligada_a_abertura_ignora_as_exclusoes()
        {
            _opcoes.E8Ligada.Returns(false);

            var r = await Abrir(Fluxo(ApiId, "X1", "A1")); // como na E1a: a sem flag Pronta vai junto e é selecionável

            r.IsSuccess.Should().BeTrue();
            await _abertura.DidNotReceive().ListarFatiasExcluidasAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        }

        // ---- leitura (ObterAbertura)

        [Fact]
        public async Task A_leitura_nao_traz_a_fatia_excluida_nem_a_leva_na_conferencia_de_escopo()
        {
            var r = await Obter();

            r.Value.Fatias.Select(f => f.Codigo).Should().Equal("A1", "F1");
            r.Value.Avisos.VaoJunto.SelectMany(v => v.Arrasta).Select(a => a.Codigo).Should().NotContain("X1");
            r.Value.Avisos.VaoJunto.Select(v => v.Fatia).Should().NotContain("X1");
        }

        [Fact]
        public async Task Limpezas_traz_a_exclusao_sem_flag_sem_linha_L_com_bloqueia_e_a_issue_pelo_projeto_da_fatia()
        {
            var r = await Obter();

            var limpeza = r.Value.Avisos.LimpezasPendentes.Should().ContainSingle().Which;
            limpeza.ProjetoId.Should().Be(ApiId);
            var item = limpeza.Itens.Should().ContainSingle().Which;
            (item.Codigo, item.Fatia, item.Bloqueia).Should().Be(("X1-L", "X1", true));
            item.Issue.Should().Be(new IssueDeLimpezaDto(33, "/g/alfa-workspace/-/issues/33"));
        }

        [Fact]
        public async Task Limpezas_da_exclusao_sem_flag_cuja_fatia_sumiu_do_mapa_ainda_bloqueia_em_todos_os_projetos_da_aplicacao()
        {
            Fatias(Fatia("A1", EstadoDaFatia.ProntaParaEntrega)); // X1 saiu do mapa: sem linha, sem repositórios conhecidos

            var r = await Obter();

            var itens = r.Value.Avisos.LimpezasPendentes.SelectMany(l => l.Itens).ToList();
            itens.Should().NotBeEmpty("a exclusão sem flag não pode deixar de bloquear só porque o mapa perdeu a linha");
            itens.Should().OnlyContain(i => i.Fatia == "X1" && i.Bloqueia);
        }

        [Fact]
        public async Task Limpezas_com_a_linha_L_pendente_no_mapa_nao_duplica_o_item()
        {
            Fatias(
                Fatia("X1", EstadoDaFatia.ProntaParaEntrega, flag: false), Fatia("A1", EstadoDaFatia.ProntaParaEntrega),
                Fatia("X1-L", EstadoDaFatia.ComSpec, status: "em-andamento", limpezaDe: "X1"));

            var r = await Obter();

            var item = r.Value.Avisos.LimpezasPendentes.Single().Itens.Should().ContainSingle().Which;
            (item.Codigo, item.Bloqueia).Should().Be(("X1-L", true));
        }

        [Fact]
        public async Task Limpezas_com_a_linha_L_feito_nao_traz_a_exclusao()
        {
            Fatias(
                Fatia("X1", EstadoDaFatia.ProntaParaEntrega, flag: false), Fatia("A1", EstadoDaFatia.ProntaParaEntrega),
                Fatia("X1-L", EstadoDaFatia.ProntaParaEntrega, status: "feito", limpezaDe: "X1"));

            var r = await Obter();

            r.Value.Avisos.LimpezasPendentes.Should().BeEmpty();
        }

        [Fact]
        public async Task Limpezas_da_exclusao_com_flag_e_so_aviso_sem_bloqueio()
        {
            Excluidas([Excl("X1", false, null)]);
            Fatias(Fatia("X1", EstadoDaFatia.ProntaParaEntrega), Fatia("A1", EstadoDaFatia.ProntaParaEntrega));

            var r = await Obter();

            var item = r.Value.Avisos.LimpezasPendentes.Single().Itens.Should().ContainSingle().Which;
            (item.Fatia, item.Bloqueia, item.Issue).Should().Be(("X1", false, (IssueDeLimpezaDto?)null));
        }

        [Fact]
        public async Task Com_E8_desligada_a_leitura_e_a_da_E1a()
        {
            _opcoes.E8Ligada.Returns(false);

            var r = await Obter();

            r.Value.Fatias.Select(f => f.Codigo).Should().Equal("X1", "A1", "F1");
            r.Value.Avisos.LimpezasPendentes.Should().BeEmpty();
            await _abertura.DidNotReceive().ListarFatiasExcluidasAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        }
    }
}
