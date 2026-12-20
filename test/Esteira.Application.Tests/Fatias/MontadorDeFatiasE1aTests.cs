using AwesomeAssertions;
using Esteira.Application.Fatias;
using Esteira.Application.Interfaces.Integracoes;

namespace Esteira.Application.Tests.Fatias
{
    // E1a.1, critério 3: `flag:` da spec, "Depende de" e a Fatia de limpeza chegam à FatiaLida.
    [Trait("Fatia", "E1a")]
    public class MontadorDeFatiasE1aTests
    {
        private const string Mapa = """
            ## Mapa de fatias

            | Status | # | Fatia | Repositório | Quem executa | Depende de | Toca em |
            |---|---|---|---|---|---|---|
            | — | V6 | Seis — [`v6.md`](feature/v/v6.md) | api | x | B2, V5 | a |
            | — | V7 | Sete — [`v7.md`](feature/v/v7.md) | api | x | — | a |
            | — | V7-L | Limpeza da V7 | api | x | V7 | a |
            """;

        private static IReadOnlyList<FatiaLida> Montar(Dictionary<string, string> specs) => MontadorDeFatias.Montar(
            Mapa, [], new Dictionary<RepositorioFatia, IReadOnlyList<MergeRequestGitLabDto>>(), specs, new Dictionary<long, string>());

        [Fact]
        public void Flag_nao_da_spec_e_depende_de_do_mapa_chegam_a_fatia()
        {
            var fatias = Montar(new()
            {
                ["specs/feature/v/v6.md"] = "# V6 — Seis\n\nrisco: baixo\nbase: x\nflag: sim\n",
                ["specs/feature/v/v7.md"] = "# V7 — Sete\n\nrisco: baixo\nbase: x\nflag: não\n",
            });

            fatias.Single(f => f.Codigo == "V6").Flag.Should().BeTrue();
            fatias.Single(f => f.Codigo == "V6").DependeDe.Should().Equal("B2", "V5");
            fatias.Single(f => f.Codigo == "V7").Flag.Should().BeFalse();
        }

        [Fact]
        public void Sem_spec_o_flag_conta_como_sim_e_a_limpeza_aponta_para_a_fatia()
        {
            var fatias = Montar([]);

            fatias.Single(f => f.Codigo == "V6").Flag.Should().BeTrue();
            fatias.Single(f => f.Codigo == "V7-L").LimpezaDe.Should().Be("V7");
            fatias.Single(f => f.Codigo == "V7").LimpezaDe.Should().BeNull();
        }

        [Fact]
        public void Spec_com_caminho_mas_nao_lida_deixa_o_flag_desconhecido()
        {
            var fatias = Montar(new() { ["specs/feature/v/v7.md"] = "# V7 — Sete\n\nrisco: baixo\nbase: x\nflag: não\n" });

            fatias.Single(f => f.Codigo == "V6").FlagConhecido.Should().BeFalse();
            fatias.Single(f => f.Codigo == "V7").FlagConhecido.Should().BeTrue();
        }

        [Fact]
        public void Linha_sem_caminho_de_spec_formato_anterior_tem_flag_conhecido()
        {
            var fatias = MontadorDeFatias.Montar(
                "## Mapa de fatias\n\n| Status | Fatia | Título | Repositório |\n|---|---|---|---|\n| — | W1 | Sem link | api |\n",
                [], new Dictionary<RepositorioFatia, IReadOnlyList<MergeRequestGitLabDto>>(), new Dictionary<string, string>(), new Dictionary<long, string>());

            var w1 = fatias.Single(f => f.Codigo == "W1");
            w1.CaminhoSpec.Should().BeNull();
            w1.FlagConhecido.Should().BeTrue();
            w1.Flag.Should().BeTrue();
        }
    }
}
