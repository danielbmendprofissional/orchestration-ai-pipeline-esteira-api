using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Queries.Abertura;
using Esteira.Application.Fatias;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Fatias;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Aplicacoes;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas
{
    // E6.7, critérios 20 e 22: a Abertura devolve `contract` por Fatia, Projeto em rollback e Fatia "a limpar" (só com Features:E6).
    [Trait("Fatia", "E6")]
    public class ObterAberturaE6Tests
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
        private readonly IOpcoesDaOrquestracao _opcoes = Substitute.For<IOpcoesDaOrquestracao>();

        private readonly AplicacaoNoPainel _app = new(
            Guid.NewGuid(), "Alfa", "ALF", "g", 10, "g/alfa-workspace",
            [new ProjetoNoPainel(RepositorioFatia.Api, 1, "g/alfa-api"), new ProjetoNoPainel(RepositorioFatia.Frontend, 2, "g/alfa-front")]);

        public ObterAberturaE6Tests()
        {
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
            _abertura.ListarProjetosEmRollbackAsync(_app.Id, Arg.Any<CancellationToken>()).Returns([ApiId]);
            _abertura.ListarFatiasALimparAsync(_app.Id, Arg.Any<CancellationToken>()).Returns(["A2"]);
            _opcoes.E6Ligada.Returns(true);
            _painel.ObterAsync(Arg.Any<AplicacaoDoPainel>(), Arg.Any<CancellationToken>()).Returns(
                new ResultadoDoPainel(_app.Id.ToString(), SituacaoDoPainel.Ok,
                [Fatia("A1", contract: true), Fatia("A2", contract: false)], DateTimeOffset.UtcNow, false, null));
        }

        private static FatiaLida Fatia(string codigo, bool contract) => new(
            codigo, $"Título {codigo}", "—", true, [RepositorioFatia.Api], "baixo", true, $"specs/{codigo}.md", 7,
            new ResultadoDeEstado(EstadoDaFatia.ProntaParaEntrega, null, false, false), false, null, true, [], null, true, contract);

        private Task<Esteira.Domain.Common.Resultados.Result<AberturaDto>> Obter()
            => new ObterAberturaHandler(_apps, _painel, _entregas, _abertura, _acesso, _autorizacao, _usuario, _opcoes)
                .Handle(new ObterAberturaQuery(_app.Id), Ct);

        [Fact]
        public async Task Com_E6_a_Fatia_leva_contract_e_a_cancelada_com_limpeza_aberta_vem_como_aLimpar()
        {
            var r = await Obter();

            r.IsSuccess.Should().BeTrue();
            var a1 = r.Value.Fatias.Single(f => f.Codigo == "A1");
            var a2 = r.Value.Fatias.Single(f => f.Codigo == "A2");
            (a1.Contract, a1.ALimpar).Should().Be((true, false));
            (a2.Contract, a2.ALimpar).Should().Be((false, true));
        }

        [Fact]
        public async Task Com_E6_o_Projeto_com_rollback_aberto_vem_emRollback()
        {
            var r = await Obter();

            r.Value.Projetos.Single(p => p.Id == ApiId).EmRollback.Should().BeTrue();
            r.Value.Projetos.Single(p => p.Id == FrontId).EmRollback.Should().BeFalse();
        }

        [Fact]
        public async Task Sem_E6_nada_de_rollback_nem_de_limpeza_mas_o_contract_da_spec_segue_a_leitura()
        {
            _opcoes.E6Ligada.Returns(false);

            var r = await Obter();

            r.Value.Projetos.Should().OnlyContain(p => !p.EmRollback);
            r.Value.Fatias.Should().OnlyContain(f => !f.ALimpar && !f.Contract);
            await _abertura.DidNotReceive().ListarProjetosEmRollbackAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        }
    }
}
