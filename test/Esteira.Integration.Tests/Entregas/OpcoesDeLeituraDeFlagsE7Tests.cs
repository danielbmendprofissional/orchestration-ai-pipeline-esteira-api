using System.ComponentModel;
using AwesomeAssertions;
using Esteira.IoC;
using Microsoft.Extensions.Configuration;

namespace Esteira.Integration.Tests.Entregas
{
    // E7.5: `Flags:IntervaloDeLeituraMinutos` (padrão 15) é a cadência do leitor de divergência. Sem container: só a leitura da configuração.
    [Trait("Fatia", "E7")]
    public class OpcoesDeLeituraDeFlagsE7Tests
    {
        private static OpcoesDaOrquestracao Opcoes(string? valor)
            => new(new ConfigurationBuilder().AddInMemoryCollection(valor is null ? [] : [new("Flags:IntervaloDeLeituraMinutos", valor)]).Build());

        [Theory, DisplayName("18: o intervalo vem de Flags:IntervaloDeLeituraMinutos; ausente, zero ou inválido cai no padrão de 15")]
        [InlineData(null, 15)]
        [InlineData("5", 5)]
        [InlineData("0", 15)]
        [InlineData("-3", 15)]
        [InlineData("abc", 15)]
        public void Intervalo(string? valor, int esperado) => Opcoes(valor).IntervaloDeLeituraDeFlagsMinutos.Should().Be(esperado);
    }
}
