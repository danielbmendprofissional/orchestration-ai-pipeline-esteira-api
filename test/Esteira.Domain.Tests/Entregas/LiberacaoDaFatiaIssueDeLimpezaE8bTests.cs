using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Domain.Entregas;

namespace Esteira.Domain.Tests.Entregas
{
    // E8b (spec 14, "Dados"): a Fatia aguardando excluída guarda o número da issue de limpeza (nulo = sem issue).
    [Trait("Fatia", "E8b")]
    public class LiberacaoDaFatiaIssueDeLimpezaE8bTests
    {
        private static readonly DateTime T0 = new(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc);

        private static LiberacaoDaFatiaEntity Excluida()
        {
            var l = LiberacaoDaFatiaEntity.Criar(1, 2, "B2", semFlag: false, T0);
            l.Excluir("sub", "Ana", "Fatia não vai mais à produção", T0).IsSuccess.Should().BeTrue();
            return l;
        }

        [Fact, DisplayName("Nasce sem issue de limpeza")]
        public void SemIssue() => Excluida().IssueDeLimpezaNumero.Should().BeNull();

        [Fact, DisplayName("Registra o número da issue uma vez")]
        public void Registra()
        {
            var l = Excluida();

            l.RegistrarIssueDeLimpeza(77).IsSuccess.Should().BeTrue();

            l.IssueDeLimpezaNumero.Should().Be(77);
        }

        [Fact, DisplayName("Repetir o mesmo número é idempotente")]
        public void Idempotente()
        {
            var l = Excluida();
            l.RegistrarIssueDeLimpeza(77);

            l.RegistrarIssueDeLimpeza(77).IsSuccess.Should().BeTrue();
        }

        [Fact, DisplayName("Outro número recusa com exclusao.issue-ja-registrada e mantém o primeiro")]
        public void Conflito()
        {
            var l = Excluida();
            l.RegistrarIssueDeLimpeza(77);

            var r = l.RegistrarIssueDeLimpeza(78);

            r.Errors.Should().ContainSingle().Which.Code.Should().Be("exclusao.issue-ja-registrada");
            l.IssueDeLimpezaNumero.Should().Be(77);
        }

        [Fact, DisplayName("Fatia que não está excluída não recebe issue de limpeza")]
        public void NaoExcluida()
        {
            var l = LiberacaoDaFatiaEntity.Criar(1, 2, "B2", semFlag: false, T0);

            var r = l.RegistrarIssueDeLimpeza(77);

            r.Errors.Should().ContainSingle().Which.Code.Should().Be("exclusao.nao-encontrada");
            l.IssueDeLimpezaNumero.Should().BeNull();
        }
    }
}
