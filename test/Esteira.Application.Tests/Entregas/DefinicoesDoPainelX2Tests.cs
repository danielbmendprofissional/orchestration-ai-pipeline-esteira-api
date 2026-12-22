using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Application.Entregas.Queries.Painel;
using Esteira.Domain.Entregas;

namespace Esteira.Application.Tests.Entregas
{
    // X2.2, critérios 6, 8 e 9: as definições do painel (Publicação, tempo até produção, intervalo por Etapa), sem banco.
    [Trait("Fatia", "X2")]
    public sealed class DefinicoesDoPainelX2Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);

        private static MarcosDoFluxo Fluxo(
            DateTime? qa = null, DateTime? hml = null, DateTime? prd = null, DateTime? liberacao = null,
            bool superado = false, bool cancelada = false, DateTime? abertura = null, bool fluxoCancelado = false)
            => new(1, T0, abertura ?? T0, qa, hml, prd, liberacao, superado, cancelada, fluxoCancelado);

        private static double? Horas(EtapaDoPainel etapa, MarcosDoFluxo m) => DefinicoesDoPainel.HorasDa(etapa).Compile()(m);

        [Fact, DisplayName("Critério 6: Fluxo com prd concluída, não superado e de Entrega não cancelada é Publicação")]
        public void Publicacao() => DefinicoesDoPainel.EhPublicacao.Compile()(Fluxo(prd: T0.AddHours(5))).Should().BeTrue();

        [Fact, DisplayName("Critério 6: Fluxo sem prd concluída não é Publicação")]
        public void SemPrdNaoPublica() => DefinicoesDoPainel.EhPublicacao.Compile()(Fluxo(qa: T0.AddHours(1))).Should().BeFalse();

        [Fact, DisplayName("Critério 6: Fluxo superado não é Publicação")]
        public void SuperadoNaoPublica() => DefinicoesDoPainel.EhPublicacao.Compile()(Fluxo(prd: T0.AddHours(5), superado: true)).Should().BeFalse();

        [Fact, DisplayName("Critério 6: Entrega cancelada não tem Publicação")]
        public void CanceladaNaoPublica() => DefinicoesDoPainel.EhPublicacao.Compile()(Fluxo(prd: T0.AddHours(5), cancelada: true)).Should().BeFalse();
[Fact, DisplayName("Fluxo cancelado (E6) não é Publicação nem Vale")] public void FluxoCanceladoNaoPublica() { DefinicoesDoPainel.EhPublicacao.Compile()(Fluxo(prd: T0.AddHours(5), fluxoCancelado: true)).Should().BeFalse(); DefinicoesDoPainel.Vale.Compile()(Fluxo(prd: T0.AddHours(5), fluxoCancelado: true)).Should().BeFalse(); }

        [Fact, DisplayName("Critério 8: tempo até produção vai da abertura da Entrega à conclusão de prd, em horas")]
        public void TempoAteProducao() => DefinicoesDoPainel.HorasAteProducao.Compile()(Fluxo(prd: T0.AddHours(36))).Should().Be(36);

        [Fact, DisplayName("Critério 8: sem prd concluída não há tempo até produção")]
        public void SemPrdSemTempo() => DefinicoesDoPainel.HorasAteProducao.Compile()(Fluxo()).Should().BeNull();

        [Fact, DisplayName("Critério 9: cada Etapa conta da conclusão da anterior à própria (Abertura, QA, HML, PRD, Liberação)")]
        public void IntervaloPorEtapa()
        {
            var m = Fluxo(abertura: T0.AddHours(1), qa: T0.AddHours(4), hml: T0.AddHours(10), prd: T0.AddHours(20), liberacao: T0.AddHours(50));

            Horas(EtapaDoPainel.Abertura, m).Should().Be(1);
            Horas(EtapaDoPainel.Qa, m).Should().Be(3);
            Horas(EtapaDoPainel.Hml, m).Should().Be(6);
            Horas(EtapaDoPainel.Prd, m).Should().Be(10);
            Horas(EtapaDoPainel.Liberacao, m).Should().Be(30);
        }

        [Fact, DisplayName("Critério 9: Etapa pulada não entra na amostra e a seguinte conta da conclusão anterior mais próxima")]
        public void EtapaPuladaIgnorada()
        {
            var m = Fluxo(qa: null, hml: T0.AddHours(6), prd: T0.AddHours(8));

            Horas(EtapaDoPainel.Qa, m).Should().BeNull();
            Horas(EtapaDoPainel.Hml, m).Should().Be(6);
            Horas(EtapaDoPainel.Prd, m).Should().Be(2);
        }

        [Fact, DisplayName("Critério 9: Etapa não concluída não entra na amostra")]
        public void EtapaNaoConcluida()
        {
            var m = Fluxo(qa: T0.AddHours(2));

            Horas(EtapaDoPainel.Hml, m).Should().BeNull();
            Horas(EtapaDoPainel.Prd, m).Should().BeNull();
            Horas(EtapaDoPainel.Liberacao, m).Should().BeNull();
        }

        [Fact, DisplayName("Critério 9: a Liberação sem prd concluída não conta")]
        public void LiberacaoSemPrd() => Horas(EtapaDoPainel.Liberacao, Fluxo(liberacao: T0.AddHours(9))).Should().BeNull();
    }
}
