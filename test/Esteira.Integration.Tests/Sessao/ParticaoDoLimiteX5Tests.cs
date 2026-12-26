using System.Net;
using AwesomeAssertions;
using Esteira.Api.Seguranca;
using Xunit;

namespace Esteira.Integration.Tests.Sessao
{
    // X5, critério 2: em IPv6 quem tem um /64 troca de endereço à vontade, então o limite é por /64.
    [Trait("Fatia", "X5")]
    public class ParticaoDoLimiteX5Tests
    {
        private static string Particao(string? ip) => LimiteDeAuth.Particao(ip is null ? null : IPAddress.Parse(ip));

        [Fact]
        public void Enderecos_do_mesmo_64_dividem_a_particao()
            => Particao("2001:db8:1:2::1").Should().Be(Particao("2001:db8:1:2:ffff:ffff:ffff:ffff"));

        [Fact]
        public void Outro_64_e_outro_IPv4_ficam_separados()
        {
            Particao("2001:db8:1:2::1").Should().NotBe(Particao("2001:db8:1:3::1"));
            Particao("203.0.113.1").Should().NotBe(Particao("203.0.113.2"));
            Particao("::ffff:203.0.113.1").Should().Be(Particao("203.0.113.1"));
        }
    }
}
