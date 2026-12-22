using AwesomeAssertions;
using Esteira.Domain.Analises;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;

namespace Esteira.Domain.Tests.Entregas
{
    // X6.4, critério 11: a regra do painel (Vale, EhPublicacao, HorasDa, Vigentes) mora no Domain, sem banco.
    [Trait("Fatia", "X6")]
    public sealed class DefinicoesDoPainelX6Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);

        private static MarcosDoFluxo Fluxo(DateTime? prd = null, bool superado = false)
            => new(1, T0, T0.AddHours(1), null, null, prd, null, superado, false, false);

        [Fact(DisplayName = "Critério 11: o Domain decide o que vale, o que é Publicação e as horas de cada Etapa")]
        public void ValePublicacaoEHoras()
        {
            var publicado = Fluxo(prd: T0.AddHours(5));

            DefinicoesDoPainel.Vale.Compile()(publicado).Should().BeTrue();
            DefinicoesDoPainel.EhPublicacao.Compile()(publicado).Should().BeTrue();
            DefinicoesDoPainel.EhPublicacao.Compile()(Fluxo(prd: T0.AddHours(5), superado: true)).Should().BeFalse();
            DefinicoesDoPainel.HorasDa(EtapaDoPainel.Prd).Compile()(publicado).Should().Be(4);
        }

        [Fact(DisplayName = "Critério 11: o Domain decide a decisão vigente do gate, a última por Fluxo, Ambiente e Momento")]
        public void DecisaoVigente()
        {
            DecisaoDoGateEntity Decisao(long fluxo, DecisaoGate decisao, int hora, long pipeline)
                => DecisaoDoGateEntity.Criar(fluxo, AmbienteDeploy.Hml, MomentoDoGate.Gate,
                    new AvaliacaoDoGate(decisao, new ContagemDeSeveridade(0, 0, 0, 0), null), pipeline, T0.AddHours(hora));

            var antiga = Decisao(1, DecisaoGate.Bloqueado, 1, 10);
            var nova = Decisao(1, DecisaoGate.Liberado, 2, 11);
            var outroFluxo = Decisao(2, DecisaoGate.Bloqueado, 1, 12);

            DefinicoesDoPainel.Vigentes(new[] { antiga, nova, outroFluxo }.AsQueryable(), _ => true)
                .ToList().Should().BeEquivalentTo([nova, outroFluxo]);
        }
    }
}
