using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Fatias;
using Esteira.Application.Fatias.Decisoes;
using Esteira.Application.Interfaces.Fatias;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Fatias;

namespace Esteira.Application.Tests.Fatias
{
    // X6 (critério 9): a gaveta de review da Fatia não lista Ações de Fluxo.
    [Trait("Fatia", "X6")]
    public class GavetaSemAcoesDeFluxoX6Tests
    {
        private static readonly AplicacaoNoPainel App = new(
            Guid.NewGuid(), "App", "APP", "g", 10, "g/ws", [new ProjetoNoPainel(RepositorioFatia.Api, 1, "g/api", 100)]);

        private static readonly DateTime T0 = new(2026, 11, 23, 10, 0, 0, DateTimeKind.Utc);

        private static readonly FatiaLida Fatia = new(
            "P2", "T", "—", true, [RepositorioFatia.Api], "alto", true, "specs/x.md", 7,
            new ResultadoDeEstado(EstadoDaFatia.EmRevisao, null, false, false), false,
            new DetalheDaFatia(null, null, [], [], [new MrDaGaveta(RepositorioFatia.Api, 3, "P2 — T", "opened", "feature/p2", "success")]));

        private static AcaoNaFatia Acao(TipoAcaoBot tipo, int minutos)
            => new(Guid.NewGuid(), "P2", tipo, EstadoAcaoBot.Falhou, 100, RepositorioFatia.Api, 3, "Ana", T0.AddMinutes(minutos), T0.AddMinutes(minutos),
                "gitlab.indisponivel", null);

        [Theory, DisplayName("9: Ação de Fluxo não aparece na lista da gaveta de review")]
        [InlineData(TipoAcaoBot.ComentarAtalho)]
        [InlineData(TipoAcaoBot.DispararFluxo)]
        [InlineData(TipoAcaoBot.Promover)]
        [InlineData(TipoAcaoBot.Reexecutar)]
        [InlineData(TipoAcaoBot.CancelarPipeline)]
        public void DeFluxoFica_fora(TipoAcaoBot tipo)
        {
            var review = Acao(TipoAcaoBot.AbrirReview, 0);

            var r = DerivadorDeRevisao.Derivar(new AcessoAplicacao(true, []), App, Fatia, [review, Acao(tipo, 1)], null);

            r.Lista.Should().ContainSingle().Which.Id.Should().Be(review.Id);
        }

        [Fact, DisplayName("9: as quatro Ações de review continuam na lista")]
        public void DeReviewContinuam()
        {
            TipoAcaoBot[] tipos = [TipoAcaoBot.AbrirReview, TipoAcaoBot.Aprovar, TipoAcaoBot.Reprovar, TipoAcaoBot.Reabrir];

            var r = DerivadorDeRevisao.Derivar(new AcessoAplicacao(true, []), App, Fatia, [.. tipos.Select(Acao)], null);

            r.Lista.Select(a => a.Tipo).Should().Equal("abrir-review", "aprovar", "reprovar", "reabrir");
        }
    }
}
