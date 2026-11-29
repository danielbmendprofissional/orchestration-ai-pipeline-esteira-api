using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Domain.Fatias;

namespace Esteira.Domain.Tests.Fatias
{
    // P2c.2: a Ação `reabrir` não carrega texto (o comentário na MR é fixo, do executor) e tem chave própria.
    [Trait("Fatia", "P2c")]
    public class AcaoBotReabrirTests
    {
        private static readonly DateTime T0 = new(2026, 11, 29, 10, 0, 0, DateTimeKind.Utc);

        [Fact, DisplayName("4: Reabrir nasce pedida, sem comentário, com a chave <app>:<fatia>:reabrir:<projeto>:<mr>:<tentativa>")]
        public void Criar_reabrir()
        {
            var r = AcaoBotEntity.Criar(7, "p2c", 11, 42, TipoAcaoBot.Reabrir, 2, null, 5, null, T0);

            r.IsSuccess.Should().BeTrue();
            r.Value.Estado.Should().Be(EstadoAcaoBot.Pedida);
            r.Value.ChaveIdempotencia.Should().Be("7:p2c:reabrir:11:42:2");
        }

        [Theory, DisplayName("4: Reabrir com comentário é recusado (fatia.comentario-invalido)")]
        [InlineData("texto")]
        [InlineData("")]
        public void Reabrir_nao_aceita_comentario(string comentario)
        {
            var r = AcaoBotEntity.Criar(7, "p2c", 11, 42, TipoAcaoBot.Reabrir, 1, null, 5, comentario, T0);

            r.IsSuccess.Should().BeFalse();
            r.Errors.Should().ContainSingle().Which.Code.Should().Be("fatia.comentario-invalido");
        }
    }
}
