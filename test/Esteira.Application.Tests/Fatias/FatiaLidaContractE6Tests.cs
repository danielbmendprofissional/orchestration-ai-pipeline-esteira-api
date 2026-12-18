using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Application.Fatias;
using Esteira.Application.Interfaces.Integracoes;

namespace Esteira.Application.Tests.Fatias
{
    // E6.5: a Fatia lida (Painel/Abertura) devolve `contract` do cabeçalho da spec (ausente ou `não` = false).
    [Trait("Fatia", "E6")]
    public class FatiaLidaContractE6Tests
    {
        private static readonly string Mapa = FixturesFatias.Ler("mapa-de-fatias.md");

        [Theory, DisplayName("E6.5: FatiaLida.Contract vem do `contract:` da spec")]
        [InlineData("contract: sim\n", true)]
        [InlineData("contract: não\n", false)]
        [InlineData("", false)]
        public void ExpoeContract(string linhaContract, bool esperado)
        {
            var issues = new[] { new IssueGitLabDto(37, "P1 — Painel de Fatias", "opened", ["em-execucao"]) };
            var spec = "# 01 — Painel\n\nrisco: alto\nbase: a\nflag: sim\n" + linhaContract + "\n## Contexto\n";
            var specs = new Dictionary<string, string> { ["specs/feature/painel/01-painel-de-fatias.md"] = spec };

            var fatias = MontadorDeFatias.Montar(Mapa, issues,
                new Dictionary<RepositorioFatia, IReadOnlyList<MergeRequestGitLabDto>>(), specs, new Dictionary<long, string>());

            fatias.Single(f => f.Codigo == "P1").Contract.Should().Be(esperado);
        }
    }
}
