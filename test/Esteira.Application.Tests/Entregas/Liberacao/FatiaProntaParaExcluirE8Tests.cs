using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas.Liberacao;
using Esteira.Application.Fatias;
using Esteira.Application.Fatias.Consultas;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Fatias;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Common.Resultados;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas.Liberacao
{
    // E8.2 (critérios 1, 5 e 7): a releitura fresca da Fatia no GitLab antes de Excluir a Pronta; GitLab fora recusa, nunca presume.
    [Trait("Fatia", "E8")]
    public class FatiaProntaParaExcluirE8Tests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private readonly IPainelAplicacaoQuery _apps = Substitute.For<IPainelAplicacaoQuery>();
        private readonly IPainelDeFatias _painel = Substitute.For<IPainelDeFatias>();
        private readonly IEntregasDasFatiasQuery _entregas = Substitute.For<IEntregasDasFatiasQuery>();
        private readonly IUsuarioAtual _usuario = Substitute.For<IUsuarioAtual>();
        private readonly Guid _appPublica = Guid.NewGuid();
        private readonly AplicacaoNoPainel _app;

        public FatiaProntaParaExcluirE8Tests()
        {
            _app = new AplicacaoNoPainel(_appPublica, "Valuto", "VAL", "g/valuto", 10, "g/valuto/ws",
                [new ProjetoNoPainel(RepositorioFatia.Api, 20, "g/valuto/api", 71)]);
            _usuario.Id.Returns("sub-1");
            _apps.ListarVisiveisAsync("sub-1", Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns([_app]);
            _entregas.ListarAsync(_appPublica, Arg.Any<CancellationToken>()).Returns(new Dictionary<string, Guid>());
            Lido(Fatia("B3", EstadoDaFatia.ProntaParaEntrega));
        }

        private static FatiaLida Fatia(string codigo, EstadoDaFatia estado, bool flag = true, bool flagConhecido = true) => new(
            codigo, "Titulo", "—", true, [RepositorioFatia.Api], "alto", true, "specs/x.md", 7,
            new ResultadoDeEstado(estado, null, false, false), false, null, flag, null, null, flagConhecido);

        private void Lido(params FatiaLida[] fatias)
            => _painel.ObterFrescoAsync(Arg.Any<AplicacaoDoPainel>(), Arg.Any<CancellationToken>())
                .Returns(new ResultadoDoPainel("k", SituacaoDoPainel.Ok, fatias, DateTimeOffset.UtcNow, false, null));

        private Task<Result<FatiaProntaLida>> Ler(string codigo = " b3 ")
            => new FatiaProntaParaExcluir(_apps, _painel, _entregas, _usuario).LerAsync(_appPublica, codigo, Ct);

        [Theory, DisplayName("1: Pronta fora de Entrega aberta, com ou sem flag: devolve o código e o SemFlag lido da spec")]
        [InlineData(true, false)]
        [InlineData(false, true)]
        public async Task ProntaLivre(bool flag, bool semFlag)
        {
            Lido(Fatia("B3", EstadoDaFatia.ProntaParaEntrega, flag));

            var r = await Ler();

            r.IsSuccess.Should().BeTrue();
            (r.Value.Codigo, r.Value.SemFlag).Should().Be(("B3", semFlag));
            await _painel.Received(1).ObterFrescoAsync(Arg.Any<AplicacaoDoPainel>(), Arg.Any<CancellationToken>());
        }

        [Theory, DisplayName("5: Fatia que não está Pronta: 409 exclusao.fatia-nao-pronta")]
        [InlineData(EstadoDaFatia.EmExecucao)]
        [InlineData(EstadoDaFatia.EmRevisao)]
        [InlineData(EstadoDaFatia.Liberada)]
        public async Task NaoPronta(EstadoDaFatia estado)
        {
            Lido(Fatia("B3", estado));

            var r = await Ler();

            r.Errors.Should().ContainSingle(e => e.Code == "exclusao.fatia-nao-pronta" && e.Type == TipoErro.Conflict);
        }

        [Fact, DisplayName("5: Fatia em Fluxo de Entrega aberta: 409 exclusao.fatia-em-entrega, pedindo para cancelar a Entrega antes")]
        public async Task EmEntrega()
        {
            _entregas.ListarAsync(_appPublica, Arg.Any<CancellationToken>()).Returns(new Dictionary<string, Guid> { ["B3"] = Guid.NewGuid() });

            var r = await Ler();

            r.Errors.Should().ContainSingle(e => e.Code == "exclusao.fatia-em-entrega" && e.Type == TipoErro.Conflict && e.Message.Contains("cancel"));
        }

        [Fact, DisplayName("5: Fatia que o mapa não tem: 404 fatia.nao-encontrada")]
        public async Task Inexistente()
        {
            Lido(Fatia("B9", EstadoDaFatia.ProntaParaEntrega));

            var r = await Ler();

            r.Errors.Should().ContainSingle(e => e.Code == "fatia.nao-encontrada" && e.Type == TipoErro.NotFound);
        }

        [Fact, DisplayName("6: spec ilegível (flag desconhecido): 422 exclusao.flag-desconhecido")]
        public async Task FlagDesconhecido()
        {
            Lido(Fatia("B3", EstadoDaFatia.ProntaParaEntrega, flagConhecido: false));

            var r = await Ler();

            r.Errors.Should().ContainSingle(e => e.Code == "exclusao.flag-desconhecido" && e.Type == TipoErro.Failure);
        }

        [Theory, DisplayName("7: GitLab fora na releitura: gitlab.indisponivel, nunca presume a Fatia Pronta")]
        [InlineData(SituacaoDoPainel.Falha)]
        [InlineData(SituacaoDoPainel.SemWorkspace)]
        public async Task GitLabFora(SituacaoDoPainel situacao)
        {
            _painel.ObterFrescoAsync(Arg.Any<AplicacaoDoPainel>(), Arg.Any<CancellationToken>())
                .Returns(new ResultadoDoPainel("k", situacao, [], null, false, null));

            var r = await Ler();

            r.IsSuccess.Should().BeFalse();
            r.Errors[0].Code.Should().BeOneOf("gitlab.indisponivel", PainelErros.SemWorkspace.Code);
            await _entregas.DidNotReceiveWithAnyArgs().ListarAsync(default, default);
        }
    }
}
