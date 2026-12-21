using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Queries.Abertura;
using Esteira.Application.Fatias;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Fatias;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas
{
    // E8b.3, critérios 3 e 11: LimpezaPendenteDto da Abertura ganha idadeDias e vencida (nada novo bloqueia).
    [Trait("Fatia", "E8b")]
    public class AberturaLimpezaE8bTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private sealed class RelogioFixo(DateTimeOffset agora) : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => agora;
        }

        private static readonly DateTimeOffset Agora = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
        private static readonly Guid ApiId = Guid.NewGuid();

        private readonly IPainelAplicacaoQuery _apps = Substitute.For<IPainelAplicacaoQuery>();
        private readonly IPainelDeFatias _painel = Substitute.For<IPainelDeFatias>();
        private readonly IEntregasDasFatiasQuery _entregas = Substitute.For<IEntregasDasFatiasQuery>();
        private readonly IAberturaQuery _abertura = Substitute.For<IAberturaQuery>();
        private readonly IAcessoAplicacaoQuery _acesso = Substitute.For<IAcessoAplicacaoQuery>();
        private readonly IAutorizacaoAplicacao _autorizacao = Substitute.For<IAutorizacaoAplicacao>();
        private readonly IUsuarioAtual _usuario = Substitute.For<IUsuarioAtual>();
        private readonly IOpcoesDaEntrega _opcoes = Substitute.For<IOpcoesDaEntrega>();

        private readonly AplicacaoNoPainel _app = new(
            Guid.NewGuid(), "Alfa", "ALF", "g", 10, "g/alfa-workspace", [new ProjetoNoPainel(RepositorioFatia.Api, 1, "g/alfa-api")], 30);

        public AberturaLimpezaE8bTests()
        {
            _opcoes.E8Ligada.Returns(true);
            _opcoes.E8bLigada.Returns(true);
            _usuario.Id.Returns("sub-1");
            _apps.ListarVisiveisAsync("sub-1", false, Arg.Any<CancellationToken>()).Returns(_ => [_app]);
            _acesso.ResolverIdAsync(_app.Id, Arg.Any<CancellationToken>()).Returns(7);
            _autorizacao.ObterAcessoAsync(7, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(false, [PapelAplicacao.Membro]));
            _entregas.ListarAsync(_app.Id, Arg.Any<CancellationToken>()).Returns(new Dictionary<string, Guid>());
            _abertura.ListarProjetosAsync(_app.Id, Arg.Any<CancellationToken>()).Returns([new ProjetoDaAbertura(ApiId, "alfa-api", RepositorioFatia.Api, [], [])]);
            var fatias = new[] { Fatia("X1"), Fatia("X2"), Fatia("X3") };
            _painel.ObterAsync(Arg.Any<AplicacaoDoPainel>(), Arg.Any<CancellationToken>())
                .Returns(new ResultadoDoPainel(_app.Id.ToString(), SituacaoDoPainel.Ok, fatias, DateTimeOffset.UtcNow, false, null));
            Excluidas(Excl("X1", 30), Excl("X2", 31));
        }

        private static FatiaLida Fatia(string codigo) => new(
            codigo, $"Título {codigo}", "feito", true, [RepositorioFatia.Api], "baixo", true, $"specs/{codigo}.md", 7,
            new ResultadoDeEstado(EstadoDaFatia.ProntaParaEntrega, null, false, false), false, null, true, [], null);

        private static FatiaExcluidaEntity Excl(string codigo, int diasAtras)
        {
            var x = FatiaExcluidaEntity.Excluir(7, codigo, false, "sub-9", "Caio", "Não vamos mais usar", Agora.UtcDateTime.AddDays(-diasAtras).AddHours(-2)).Value;
            x.RegistrarIssueDeLimpeza(33);
            return x;
        }

        private void Excluidas(params FatiaExcluidaEntity[] lista)
            => _abertura.ListarFatiasExcluidasAsync(_app.Id, Arg.Any<CancellationToken>()).Returns(lista);

        private async Task<IReadOnlyList<LimpezaPendenteDto>> Limpezas()
        {
            var r = await new ObterAberturaHandler(_apps, _painel, _entregas, _abertura, _acesso, _autorizacao, _usuario, null, _opcoes, new RelogioFixo(Agora))
                .Handle(new ObterAberturaQuery(_app.Id), Ct);
            return r.Value.Avisos.LimpezasPendentes.Single().Itens;
        }

        [Fact]
        public async Task Item_da_exclusao_leva_idadeDias_e_vencida_so_depois_do_prazo_e_nada_novo_bloqueia()
        {
            var itens = await Limpezas();

            var x1 = itens.Single(i => i.Fatia == "X1");
            var x2 = itens.Single(i => i.Fatia == "X2");
            (x1.IdadeDias, x1.Vencida).Should().Be((30, false));
            (x2.IdadeDias, x2.Vencida).Should().Be((31, true));
            x2.Bloqueia.Should().BeFalse();
        }

        [Fact]
        public async Task Com_E8b_desligada_o_item_e_o_da_E8_sem_idade_nem_vencida()
        {
            _opcoes.E8bLigada.Returns(false);

            var itens = await Limpezas();

            itens.Should().OnlyContain(i => i.IdadeDias == null && i.Vencida == null);
        }
    }
}
