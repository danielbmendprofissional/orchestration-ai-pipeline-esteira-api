using AwesomeAssertions;
using Esteira.Application.Fatias;

namespace Esteira.Application.Tests.Fatias
{
    // E1a.1, critério 3: o mapa traz a coluna "Depende de" e as linhas `<código>-L` (limpeza, ADR-0025).
    [Trait("Fatia", "E1a")]
    public class LeitorDoMapaDependenciasE1aTests
    {
        private const string Mapa = """
            ## Mapa de fatias

            | Status | # | Fatia | Repositório | Quem executa | Depende de | Toca em (estimado) |
            |---|---|---|---|---|---|---|
            | feito | B2 | Result — [`b2.md`](feature/base/b2.md) · #2 | api | `/implement-task` | M0 | api:comum |
            | — | V6 | Seis — [`v6.md`](feature/v/v6.md) · #6 | api + frontend | `/implement-task` | B2, E7b | api:v |
            | — | V7 | Sete — [`v7.md`](feature/v/v7.md) · #7 | frontend | `/implement-task` | — | front:v |
            | — | V8 | Oito | api | `/implement-task` | V6 e V7 (ADR-0023), M0 | api:v |
            | — | B2-L | Limpeza da B2 — [`l.md`](feature/base/l.md) · #9 | api | `/implement-task` | B2 | api:comum |
            | feito | V6-L | Limpeza da V6 | frontend | `/implement-task` | V6 | front:v |
            """;

        [Fact]
        public void Le_a_coluna_depende_de_como_lista_de_codigos()
        {
            var linhas = LeitorDoMapa.Ler(Mapa);

            linhas.Single(l => l.Codigo == "V6").DependeDe.Should().Equal("B2", "E7b");
            linhas.Single(l => l.Codigo == "B2").DependeDe.Should().Equal("M0");
        }

        [Fact]
        public void Travessao_e_texto_sem_codigo_viram_lista_vazia_e_texto_livre_so_aproveita_os_codigos()
        {
            var linhas = LeitorDoMapa.Ler(Mapa);

            linhas.Single(l => l.Codigo == "V7").DependeDe.Should().BeEmpty();
            linhas.Single(l => l.Codigo == "V8").DependeDe.Should().Equal("V6", "V7", "M0");
        }

        [Fact]
        public void Mapa_no_formato_anterior_sem_a_coluna_vem_sem_dependencias()
        {
            var linhas = LeitorDoMapa.Ler("| Status | # | Fatia |\n|---|---|---|\n| — | X1 | Algo |\n");

            linhas.Single().DependeDe.Should().BeEmpty();
        }

        [Fact]
        public void Linha_de_limpeza_diz_de_que_fatia_e_e_a_comum_nao_diz()
        {
            var linhas = LeitorDoMapa.Ler(Mapa);

            linhas.Single(l => l.Codigo == "B2-L").LimpezaDe.Should().Be("B2");
            linhas.Single(l => l.Codigo == "V6-L").LimpezaDe.Should().Be("V6");
            linhas.Single(l => l.Codigo == "V6-L").Feito.Should().BeTrue();
            linhas.Single(l => l.Codigo == "B2").LimpezaDe.Should().BeNull();
        }
    }
}
