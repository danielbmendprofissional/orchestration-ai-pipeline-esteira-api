using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Domain.Entregas;

namespace Esteira.Domain.Tests.Entregas
{
    // E4b.1 (critérios 1 e 2 da spec; ticket cobre 4): value object X.Y.Z, ordem numérica e próxima versão.
    [Trait("Fatia", "E4b")]
    public class VersaoPublicadaE4bTests
    {
        private static VersaoPublicada V(string t) => VersaoPublicada.Criar(t).Value;

        [Theory, DisplayName("Formato: três inteiros sem v, sem zeros à esquerda e sem negativos")]
        [InlineData("1.0.0", true)]
        [InlineData("0.0.0", true)]
        [InlineData("12.345.6", true)]
        [InlineData("v1.0.0", false)]
        [InlineData("V1.0.0", false)]
        [InlineData("01.0.0", false)]
        [InlineData("1.00.0", false)]
        [InlineData("1.0.00", false)]
        [InlineData("-1.0.0", false)]
        [InlineData("1.0", false)]
        [InlineData("1.0.0.0", false)]
        [InlineData("1.a.0", false)]
        [InlineData("", false)]
        [InlineData(null, false)]
        public void Formato(string? texto, bool valido)
        {
            var r = VersaoPublicada.Criar(texto!);

            r.IsSuccess.Should().Be(valido);
            if (valido) r.Value.ToString().Should().Be(texto);
            else r.Errors[0].Code.Should().Be("versao.invalida");
        }

        [Fact, DisplayName("Ordem numérica por componente: 1.10.0 > 1.9.0 (não por texto)")]
        public void OrdemNumerica()
        {
            V("1.10.0").CompareTo(V("1.9.0")).Should().BePositive();
            V("1.9.0").CompareTo(V("1.10.0")).Should().BeNegative();
            V("2.0.0").CompareTo(V("1.99.99")).Should().BePositive();
            V("1.2.10").CompareTo(V("1.2.9")).Should().BePositive();
            V("1.2.3").CompareTo(V("1.2.3")).Should().Be(0);
            new[] { V("1.9.0"), V("1.10.0"), V("1.2.0") }.Max()!.ToString().Should().Be("1.10.0");
        }

        [Theory, DisplayName("Projeto sem versão: a primeira é 1.0.0, qualquer que seja o tipo")]
        [InlineData(TipoMudanca.Minor)]
        [InlineData(TipoMudanca.Major)]
        public void Primeira(TipoMudanca tipo)
            => VersaoPublicada.Proxima(tipo, null).ToString().Should().Be("1.0.0");

        [Theory, DisplayName("Minor soma 1 no Y e zera o Z; major soma 1 no X e zera Y e Z")]
        [InlineData(TipoMudanca.Minor, "1.9.4", "1.10.0")]
        [InlineData(TipoMudanca.Major, "1.9.4", "2.0.0")]
        [InlineData(TipoMudanca.Minor, "3.0.0", "3.1.0")]
        public void MinorEMajor(TipoMudanca tipo, string maior, string esperada)
            => VersaoPublicada.Proxima(tipo, V(maior)).ToString().Should().Be(esperada);

        [Fact, DisplayName("Patch (E3c) soma 1 no Z; sem maior, começa em 1.0.0")]
        public void Patch()
        {
            VersaoPublicada.ProximaPatch(V("1.9.4")).ToString().Should().Be("1.9.5");
            VersaoPublicada.ProximaPatch(null).ToString().Should().Be("1.0.0");
        }

        [Fact, DisplayName("Igualdade por valor")]
        public void Igualdade() => V("1.2.3").Should().Be(V("1.2.3"));
    }
}
