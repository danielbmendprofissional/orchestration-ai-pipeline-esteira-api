using AwesomeAssertions;
using Esteira.Application.Sessao;

namespace Esteira.Application.Tests.Sessao
{
    // Critérios 4 e 5 da B4: as regras valem também sobre o texto decodificado por percent-encoding.
    [Trait("Fatia", "B4")]
    public class ReturnUrlSeguroDecodificadoTests
    {
        [Theory]
        [InlineData("/%2f%2fevil.com")]
        [InlineData("/%2F%2Fevil.com")]
        [InlineData("/%5cevil.com")]
        [InlineData("/%5Cevil.com")]
        [InlineData("/%252f%252fevil.com")]
        [InlineData("/%25252f%25252fevil.com")]
        [InlineData("/%09/evil.com")]
        [InlineData("/%0d%0aSet-Cookie")]
        [InlineData("/%00x")]
        [InlineData("/%zz")]
        [InlineData("/abc%")]
        [InlineData("/abc%4")]
        public void Forma_decodificada_insegura_ou_malformada_vira_a_raiz(string valor)
            => ReturnUrlSeguro.Normalizar(valor).Should().Be("/");

        [Theory]
        [InlineData("/fatias?x=a%20b")]
        [InlineData("/aplicacoes/%C3%A9")]
        [InlineData("/a%2fb")]
        public void Legitimo_com_percent_encoding_passa_exatamente_como_veio(string valor)
            => ReturnUrlSeguro.Normalizar(valor).Should().Be(valor);
    }
}
