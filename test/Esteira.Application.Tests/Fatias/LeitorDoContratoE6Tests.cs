using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Application.Fatias;

namespace Esteira.Application.Tests.Fatias
{
    // E6.1 (critério 20): o leitor do contrato do Painel (P1) lê `contract: sim|não` da spec da Fatia; ausente ou `não`, false.
    [Trait("Fatia", "E6")]
    public class LeitorDoContratoE6Tests
    {
        [Theory, DisplayName("20: contract: sim expõe true; não, nao e ausente expõem false")]
        [InlineData("# 11 — X\n\nrisco: alto\nbase: a\nflag: sim\ncontract: sim\n", true)]
        [InlineData("# 11 — X\n\nrisco: alto\nbase: a\nflag: sim\ncontract: Sim\n", true)]
        [InlineData("# 11 — X\n\nrisco: alto\nbase: a\nflag: sim\ncontract: não\n", false)]
        [InlineData("# 11 — X\n\nrisco: alto\nbase: a\nflag: sim\ncontract: nao\n", false)]
        [InlineData("# 11 — X\n\nrisco: alto\nbase: a\nflag: sim\n", false)]
        [InlineData("# 11 — X\n\nrisco: alto\nbase: a\nflag: sim\ncontract:\n", false)]
        public void LeContract(string texto, bool esperado)
        {
            LeitorDeSpec.Ler(texto).Contract.Should().Be(esperado);
        }

        [Fact, DisplayName("20: contract com comentário HTML na linha é lido; só vale no cabeçalho (antes da primeira seção)")]
        public void SoNoCabecalho()
        {
            LeitorDeSpec.Ler("# 11 — X\n\nrisco: alto   <!-- x -->\nbase: a\nflag: sim\ncontract: sim   <!-- migração contract -->\n").Contract.Should().BeTrue();
            LeitorDeSpec.Ler("# 11 — X\n\nrisco: alto\nbase: a\nflag: sim\n\n## Contexto\ncontract: sim\n").Contract.Should().BeFalse();
        }

        [Fact, DisplayName("20: contract ausente não marca a spec como formato anterior")]
        public void AusenteNaoEhFormatoAnterior()
        {
            LeitorDeSpec.Ler("# 11 — X\n\nrisco: alto\nbase: a\nflag: sim\n").FormatoAnterior.Should().BeFalse();
        }
    }
}
