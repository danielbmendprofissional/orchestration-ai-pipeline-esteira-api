using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas.Commands.Abrir;
using Esteira.Application.Entregas.Queries.Abertura;
using Esteira.Application.Fatias;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Fatias;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Aplicacoes;
using MediatR;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas
{
    // E6.7, critério 20: a Abertura por seleção grava `ComContract` por Fatia do Fluxo, lido do `contract:` da spec (o cliente manda só os códigos).
    [Trait("Fatia", "E6")]
    public class AberturaDeEntregaE6Tests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private static readonly Guid ApiId = Guid.NewGuid();

        private readonly IPainelAplicacaoQuery _apps = Substitute.For<IPainelAplicacaoQuery>();
        private readonly IPainelDeFatias _painel = Substitute.For<IPainelDeFatias>();
        private readonly IEntregasDasFatiasQuery _entregas = Substitute.For<IEntregasDasFatiasQuery>();
        private readonly IAberturaQuery _abertura = Substitute.For<IAberturaQuery>();
        private readonly IAcessoAplicacaoQuery _acesso = Substitute.For<IAcessoAplicacaoQuery>();
        private readonly IAutorizacaoAplicacao _autorizacao = Substitute.For<IAutorizacaoAplicacao>();
        private readonly IUsuarioAtual _usuario = Substitute.For<IUsuarioAtual>();
        private readonly IMediator _mediator = Substitute.For<IMediator>();

        private readonly AplicacaoNoPainel _app = new(
            Guid.NewGuid(), "Alfa", "ALF", "g", 10, "g/alfa-workspace", [new ProjetoNoPainel(RepositorioFatia.Api, 1, "g/alfa-api")]);

        public AberturaDeEntregaE6Tests()
        {
            _usuario.Id.Returns("sub-1");
            _apps.ListarVisiveisAsync("sub-1", false, Arg.Any<CancellationToken>()).Returns([_app]);
            _acesso.ResolverIdAsync(_app.Id, Arg.Any<CancellationToken>()).Returns(7);
            _autorizacao.ObterAcessoAsync(7, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(false, [PapelAplicacao.Membro]));
            _entregas.ListarAsync(_app.Id, Arg.Any<CancellationToken>()).Returns(new Dictionary<string, Guid>());
            _abertura.ListarProjetosAsync(_app.Id, Arg.Any<CancellationToken>()).Returns([new ProjetoDaAbertura(ApiId, "alfa-api", RepositorioFatia.Api, [], [])]);
            _mediator.Send(Arg.Any<AbrirEntregaCommand>(), Arg.Any<CancellationToken>()).Returns(Esteira.Domain.Common.Resultados.Result<Guid>.Sucesso(Guid.NewGuid()));
        }

        private static FatiaLida Fatia(string codigo, bool contract) => new(
            codigo, $"Título {codigo}", "—", true, [RepositorioFatia.Api], "baixo", true, $"specs/{codigo}.md", 7,
            new ResultadoDeEstado(EstadoDaFatia.ProntaParaEntrega, null, false, false), false, null, true, [], null, true, contract);

        [Fact]
        public async Task A_Fatia_com_contract_na_spec_vai_ao_command_com_ComContract()
        {
            _painel.ObterFrescoAsync(Arg.Any<AplicacaoDoPainel>(), Arg.Any<CancellationToken>()).Returns(
                new ResultadoDoPainel(_app.Id.ToString(), SituacaoDoPainel.Ok, [Fatia("A1", true), Fatia("A2", false)], DateTimeOffset.UtcNow, false, null));

            var r = await new AberturaDeEntrega(_apps, _painel, _entregas, _abertura, _acesso, _autorizacao, _usuario, _mediator)
                .AbrirAsync(_app.Id, "Sprint", [new FluxoDaSelecao(ApiId, "minor", ["A1", "A2"])], Ct);

            r.IsSuccess.Should().BeTrue();
            var cmd = _mediator.ReceivedCalls().Select(c => c.GetArguments()[0]).OfType<AbrirEntregaCommand>().Single();
            cmd.Fluxos[0].Fatias.Select(f => (f.Codigo, f.ComContract)).Should().Equal(("A1", true), ("A2", false));
        }
    }
}
