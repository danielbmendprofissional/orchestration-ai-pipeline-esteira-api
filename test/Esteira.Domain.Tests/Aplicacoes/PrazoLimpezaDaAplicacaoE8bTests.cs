using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Domain.Aplicacoes;

namespace Esteira.Domain.Tests.Aplicacoes
{
    // E8b (spec 14, "Dados", critério 4): prazo da limpeza por Aplicação, de 7 a 365 dias, padrão 30.
    [Trait("Fatia", "E8b")]
    public class PrazoLimpezaDaAplicacaoE8bTests
    {
        private static AplicacaoEntity Nova() => AplicacaoEntity.Criar("Valuto", "VLT", 10, "valuto").Value;

        [Fact, DisplayName("Critério 4: nasce com o prazo padrão de 30 dias")]
        public void Nasce_Com30()
        {
            Nova().PrazoLimpezaDias.Should().Be(30);
        }

        [Theory, DisplayName("Critério 4: aceita de 7 a 365, inclusive nos limites")]
        [InlineData(7)]
        [InlineData(45)]
        [InlineData(365)]
        public void Valido(int dias)
        {
            var a = Nova();

            var r = a.DefinirPrazoLimpeza(dias);

            r.IsSuccess.Should().BeTrue();
            a.PrazoLimpezaDias.Should().Be(dias);
        }

        [Fact, DisplayName("Critério 4: nulo restaura 30")]
        public void Nulo_Restaura()
        {
            var a = Nova();
            a.DefinirPrazoLimpeza(100);

            var r = a.DefinirPrazoLimpeza(null);

            r.IsSuccess.Should().BeTrue();
            a.PrazoLimpezaDias.Should().Be(30);
        }

        [Theory, DisplayName("Critério 4: fora do intervalo recusa com aplicacao.prazo-limpeza-invalido e não altera")]
        [InlineData(6)]
        [InlineData(366)]
        [InlineData(0)]
        [InlineData(-1)]
        public void Invalido(int dias)
        {
            var a = Nova();
            a.DefinirPrazoLimpeza(50);

            var r = a.DefinirPrazoLimpeza(dias);

            r.Errors.Should().ContainSingle().Which.Code.Should().Be("aplicacao.prazo-limpeza-invalido");
            a.PrazoLimpezaDias.Should().Be(50);
        }
    }
}
