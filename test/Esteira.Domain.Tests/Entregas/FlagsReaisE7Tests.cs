using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Domain.Entregas;

namespace Esteira.Domain.Tests.Entregas
{
    // E7.5 (critério 18): o features.env do overlay tem uma linha `Features__<código>=true|false` por flag; flag ausente conta como desligado.
    [Trait("Fatia", "E7")]
    public class FlagsReaisE7Tests
    {
        [Fact, DisplayName("18: interpreta o features.env, ignorando comentário e linha que não é flag, com __ ou :")]
        public void Interpreta()
        {
            var r = FlagsReais.Interpretar("# gerado\r\nFeatures__B2=true\r\nFeatures__b3=False\nFeatures:B4=true\nOutra=x\n");

            r.IsSuccess.Should().BeTrue();
            FlagsReais.Valor(r.Value, "B2").Should().Be(ValorDoFlag.Ligado);
            FlagsReais.Valor(r.Value, "B3").Should().Be(ValorDoFlag.Desligado);
            FlagsReais.Valor(r.Value, "B4").Should().Be(ValorDoFlag.Ligado);
            FlagsReais.Valor(r.Value, "B9").Should().Be(ValorDoFlag.Ausente);
        }

        [Theory, DisplayName("19: flag sem valor true ou false é leitura inválida")]
        [InlineData("Features__B2=talvez")]
        [InlineData("Features__B2")]
        public void Invalido(string conteudo) => FlagsReais.Interpretar(conteudo).IsSuccess.Should().BeFalse();

        [Fact, DisplayName("18: features.env vazio não tem flag nenhum")]
        public void Vazio() => FlagsReais.Interpretar(string.Empty).Value.Should().BeEmpty();

        [Theory, DisplayName("18: banco x cluster; ausente e desligado batem")]
        [InlineData(true, ValorDoFlag.Ligado, false)]
        [InlineData(true, ValorDoFlag.Desligado, true)]
        [InlineData(true, ValorDoFlag.Ausente, true)]
        [InlineData(false, ValorDoFlag.Desligado, false)]
        [InlineData(false, ValorDoFlag.Ausente, false)]
        [InlineData(false, ValorDoFlag.Ligado, true)]
        public void Diverge(bool banco, ValorDoFlag real, bool esperado) => FlagsReais.Diverge(banco, real).Should().Be(esperado);
    }
}
