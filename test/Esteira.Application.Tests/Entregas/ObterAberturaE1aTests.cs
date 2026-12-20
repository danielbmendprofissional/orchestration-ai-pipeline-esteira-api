using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas.Queries.Abertura;
using Esteira.Application.Fatias;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Fatias;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas
{
    // E1a.2, critério 1: a leitura da Abertura (Projetos, Fatias Prontas, permissão e avisos da Conferência de escopo).
    [Trait("Fatia", "E1a")]
    public class ObterAberturaE1aTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private static readonly Guid ApiId = Guid.NewGuid();
        private static readonly Guid FrontId = Guid.NewGuid();

        private readonly IPainelAplicacaoQuery _apps = Substitute.For<IPainelAplicacaoQuery>();
        private readonly IPainelDeFatias _painel = Substitute.For<IPainelDeFatias>();
        private readonly IEntregasDasFatiasQuery _entregas = Substitute.For<IEntregasDasFatiasQuery>();
        private readonly IAberturaQuery _abertura = Substitute.For<IAberturaQuery>();
        private readonly IAcessoAplicacaoQuery _acesso = Substitute.For<IAcessoAplicacaoQuery>();
        private readonly IAutorizacaoAplicacao _autorizacao = Substitute.For<IAutorizacaoAplicacao>();
        private readonly IUsuarioAtual _usuario = Substitute.For<IUsuarioAtual>();

        private readonly AplicacaoNoPainel _app = new(
            Guid.NewGuid(), "Alfa", "ALF", "g", 10, "g/alfa-workspace",
            [new ProjetoNoPainel(RepositorioFatia.Api, 1, "g/alfa-api"), new ProjetoNoPainel(RepositorioFatia.Frontend, 2, "g/alfa-front")]);

        public ObterAberturaE1aTests()
        {
            _usuario.Id.Returns("sub-1");
            _apps.ListarVisiveisAsync("sub-1", false, Arg.Any<CancellationToken>()).Returns([_app]);
            _acesso.ResolverIdAsync(_app.Id, Arg.Any<CancellationToken>()).Returns(7);
            Papeis(PapelAplicacao.Membro);
            _entregas.ListarAsync(_app.Id, Arg.Any<CancellationToken>()).Returns(new Dictionary<string, Guid>());
            _abertura.ListarProjetosAsync(_app.Id, Arg.Any<CancellationToken>()).Returns(
            [
                new ProjetoDaAbertura(ApiId, "alfa-api", RepositorioFatia.Api, [], ["1.2.0", "1.10.1", "1.9.9"]),
                new ProjetoDaAbertura(FrontId, "alfa-front", RepositorioFatia.Frontend, [ApiId], []),
            ]);
            Fatias();
        }

        private void Papeis(params PapelAplicacao[] papeis)
            => _autorizacao.ObterAcessoAsync(7, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(false, papeis));

        private static FatiaLida Fatia(
            string codigo, EstadoDaFatia estado, RepositorioFatia[]? repos = null, bool flag = true, string[]? dependeDe = null,
            string status = "—", string? limpezaDe = null, string risco = "baixo") => new(
            codigo, $"Título {codigo}", status, true, repos ?? [RepositorioFatia.Api], risco, true, $"specs/{codigo}.md", 7,
            new ResultadoDeEstado(estado, null, false, false), false, null, flag, dependeDe ?? [], limpezaDe);

        private void Fatias(params FatiaLida[] fatias)
            => _painel.ObterAsync(Arg.Any<AplicacaoDoPainel>(), Arg.Any<CancellationToken>()).Returns(
                new ResultadoDoPainel(_app.Id.ToString(), SituacaoDoPainel.Ok, fatias, DateTimeOffset.UtcNow, false, null));

        private Task<Result<AberturaDto>> Obter()
            => new ObterAberturaHandler(_apps, _painel, _entregas, _abertura, _acesso, _autorizacao, _usuario)
                .Handle(new ObterAberturaQuery(_app.Id), Ct);

        [Fact]
        public async Task Projetos_trazem_a_maior_versao_publicada_por_comparacao_numerica_e_dependeDe()
        {
            var r = await Obter();

            r.IsSuccess.Should().BeTrue();
            var api = r.Value.Projetos.Single(p => p.Id == ApiId);
            (api.Nome, api.VersaoEmProducao).Should().Be(("alfa-api", "1.10.1"));
            api.DependeDe.Should().BeEmpty();
            var front = r.Value.Projetos.Single(p => p.Id == FrontId);
            front.VersaoEmProducao.Should().BeNull();
            front.DependeDe.Should().Equal(ApiId);
        }

        [Fact]
        public async Task Fatias_so_prontas_com_flag_dependencias_projetos_tocados_e_emEntrega()
        {
            var entrega = Guid.NewGuid();
            Fatias(
                Fatia("A1", EstadoDaFatia.ProntaParaEntrega, [RepositorioFatia.Api, RepositorioFatia.Frontend], flag: false, dependeDe: ["A0"], risco: "alto"),
                Fatia("A2", EstadoDaFatia.EmRevisao),
                Fatia("A3", EstadoDaFatia.ProntaParaEntrega, [RepositorioFatia.Frontend]));
            _entregas.ListarAsync(_app.Id, Arg.Any<CancellationToken>()).Returns(new Dictionary<string, Guid> { ["A3"] = entrega });

            var r = await Obter();

            r.Value.Fatias.Select(f => f.Codigo).Should().Equal("A1", "A3");
            var a1 = r.Value.Fatias[0];
            (a1.Titulo, a1.Flag, a1.Risco, a1.EmEntrega, a1.EntregaId).Should().Be(("Título A1", false, "alto", false, (Guid?)null));
            a1.DependeDe.Should().Equal("A0");
            a1.Projetos.Should().BeEquivalentTo([ApiId, FrontId]);
            var a3 = r.Value.Fatias[1];
            (a3.EmEntrega, a3.EntregaId).Should().Be((true, (Guid?)entrega));
            a3.Projetos.Should().Equal(FrontId);
        }

        [Theory]
        [InlineData(false, new[] { PapelAplicacao.Membro }, true)]
        [InlineData(true, new PapelAplicacao[0], true)]
        [InlineData(false, new[] { PapelAplicacao.AprovadorTecnico }, false)]
        [InlineData(false, new[] { PapelAplicacao.Analista }, false)]
        public async Task PodeAbrir_so_para_Membro_ou_MOR(bool mor, PapelAplicacao[] papeis, bool esperado)
        {
            _autorizacao.ObterAcessoAsync(7, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(mor, papeis));

            (await Obter()).Value.Permissoes.PodeAbrir.Should().Be(esperado);
        }

        [Fact]
        public async Task Aplicacao_fora_da_visao_da_pessoa_e_404_aplicacao_nao_encontrada()
        {
            _apps.ListarVisiveisAsync("sub-1", false, Arg.Any<CancellationToken>()).Returns([]);

            var r = await Obter();

            r.IsSuccess.Should().BeFalse();
            r.Errors[0].Code.Should().Be("aplicacao.nao-encontrada");
            r.Errors[0].Type.Should().Be(TipoErro.NotFound);
        }

        [Fact]
        public async Task VaoJunto_por_Fatia_lista_as_outras_prontas_do_mesmo_Projeto_fora_de_Entrega()
        {
            Fatias(
                Fatia("A1", EstadoDaFatia.ProntaParaEntrega),
                Fatia("A2", EstadoDaFatia.ProntaParaEntrega, flag: false),
                Fatia("A3", EstadoDaFatia.ProntaParaEntrega, [RepositorioFatia.Frontend]),
                Fatia("A4", EstadoDaFatia.ProntaParaEntrega),
                Fatia("A5", EstadoDaFatia.EmRevisao));
            _entregas.ListarAsync(_app.Id, Arg.Any<CancellationToken>()).Returns(new Dictionary<string, Guid> { ["A4"] = Guid.NewGuid() });

            var junto = (await Obter()).Value.Avisos.VaoJunto;

            var a1 = junto.Single(v => v.Fatia == "A1" && v.ProjetoId == ApiId);
            a1.Arrasta.Select(x => (x.Codigo, x.Flag)).Should().Equal(("A2", false));
            junto.Single(v => v.Fatia == "A3").Arrasta.Should().BeEmpty();
            junto.Single(v => v.Fatia == "A2").Arrasta.Select(x => x.Codigo).Should().Equal("A1");
        }

        [Fact]
        public async Task Fatia_feita_nao_e_selecionavel_nem_entra_em_VaoJunto()
        {
            Fatias(
                Fatia("A1", EstadoDaFatia.ProntaParaEntrega),
                Fatia("M1", EstadoDaFatia.ProntaParaEntrega, flag: false, status: "feito"));

            var r = (await Obter()).Value;

            r.Fatias.Select(f => f.Codigo).Should().Equal("A1");
            r.Avisos.VaoJunto.Should().ContainSingle(v => v.Fatia == "A1").Which.Arrasta.Should().BeEmpty();
            r.Avisos.VaoJunto.Should().NotContain(v => v.Fatia == "M1");
        }

        // E1a.4, critério 10: dependência Pronta (ou em Entrega) sem estar `feito` no mapa = ainda não publicada, só aviso.
        [Fact]
        public async Task Dependencia_nao_publicada_vira_aviso_e_a_publicada_ou_ausente_nao()
        {
            Fatias(
                Fatia("A1", EstadoDaFatia.ProntaParaEntrega, dependeDe: ["A2", "A3", "A4", "A5"]),
                Fatia("A2", EstadoDaFatia.ProntaParaEntrega),
                Fatia("A3", EstadoDaFatia.ProntaParaEntrega, status: "feito"),
                Fatia("A4", EstadoDaFatia.EmRevisao),
                Fatia("A5", EstadoDaFatia.ProntaParaEntrega, status: "em revisão"));
            _entregas.ListarAsync(_app.Id, Arg.Any<CancellationToken>()).Returns(new Dictionary<string, Guid> { ["A4"] = Guid.NewGuid() });

            var avisos = (await Obter()).Value.Avisos.DependenciaNaoPublicada;

            avisos.Select(a => (a.Fatia, a.Dependencia)).Should().BeEquivalentTo([("A1", "A2"), ("A1", "A4"), ("A1", "A5")]);
        }

        [Fact]
        public async Task Limpezas_pendentes_por_Projeto_Fatia_sem_flag_bloqueia_e_com_flag_e_so_divida()
        {
            Fatias(
                Fatia("A1", EstadoDaFatia.ProntaParaEntrega, flag: false),
                Fatia("A1-L", EstadoDaFatia.Planejada, limpezaDe: "A1"),
                Fatia("B1", EstadoDaFatia.ProntaParaEntrega, flag: true),
                Fatia("B1-L", EstadoDaFatia.Planejada, limpezaDe: "B1"),
                Fatia("C1", EstadoDaFatia.ProntaParaEntrega, flag: false),
                Fatia("C1-L", EstadoDaFatia.ProntaParaEntrega, status: "feito", limpezaDe: "C1"));

            var limpezas = (await Obter()).Value.Avisos.LimpezasPendentes;

            var api = limpezas.Should().ContainSingle(l => l.ProjetoId == ApiId).Subject;
            api.Itens.Select(i => (i.Codigo, i.Fatia, i.Bloqueia)).Should().BeEquivalentTo([("A1-L", "A1", true), ("B1-L", "B1", false)]);
        }
    }
}
