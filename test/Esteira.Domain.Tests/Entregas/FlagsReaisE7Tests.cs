using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Domain.Entregas;

namespace Esteira.Domain.Tests.Entregas
{
    // E7.5 (critério 18): o flags-real.json é o `data` do ConfigMap (`Features__<código>` = "true"/"false"); flag ausente conta como desligado.
    [Trait("Fatia", "E7")]
    public class FlagsReaisE7Tests
    {
        [Fact, DisplayName("18: interpreta o ConfigMap com valores em texto e boolean, chave com __ ou :")]
        public void Interpreta()
        {
            var r = FlagsReais.Interpretar("""{"Features__B2":"true","Features__b3":"False","Features:B4":true,"Outra":"x"}""");

            r.IsSuccess.Should().BeTrue();
            FlagsReais.Valor(r.Value, "B2").Should().Be(ValorDoFlag.Ligado);
            FlagsReais.Valor(r.Value, "B3").Should().Be(ValorDoFlag.Desligado);
            FlagsReais.Valor(r.Value, "B4").Should().Be(ValorDoFlag.Ligado);
            FlagsReais.Valor(r.Value, "B9").Should().Be(ValorDoFlag.Ausente);
        }

        [Theory, DisplayName("19: conteúdo que não é um objeto JSON de textos/booleans é leitura inválida")]
        [InlineData("")]
        [InlineData("não é json")]
        [InlineData("[1,2]")]
        [InlineData("""{"Features__B2":"talvez"}""")]
        public void Invalido(string json) => FlagsReais.Interpretar(json).IsSuccess.Should().BeFalse();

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
