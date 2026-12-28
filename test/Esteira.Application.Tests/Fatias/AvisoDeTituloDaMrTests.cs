using AwesomeAssertions;
using Esteira.Application.Fatias;
using Esteira.Application.Interfaces.Integracoes;

namespace Esteira.Application.Tests.Fatias
{
    // MR aberta na branch da Fatia com título fora do padrão: o Painel avisa em vez de só não mostrar.
    [Trait("Fatia", "P1")]
    public class AvisoDeTituloDaMrTests
    {
        private static FatiaLida Montar(string titulo, string branch, string estado = "opened")
        {
            const string mapa = """
                | Status | # | Fatia | Repositório | Quem executa | Depende de | Toca em (estimado) |
                |---|---|---|---|---|---|---|
                | — | B3 | Rodape | frontend | Claude Code | — | front:tela |
                """;
            var mrs = new Dictionary<RepositorioFatia, IReadOnlyList<MergeRequestGitLabDto>>
            {
                [RepositorioFatia.Frontend] = [new MergeRequestGitLabDto(3, titulo, estado, branch, null, "success")],
            };

            return MontadorDeFatias.Montar(mapa, [], mrs, new Dictionary<string, string>(), new Dictionary<long, string>())[0];
        }

        [Fact]
        public void Titulo_fora_do_padrao_na_branch_da_Fatia_avisa()
            => Montar("Rodape com o flag B3", "feature/b3-rodape").Aviso.Should().Be("MR !3 com título fora do padrão: use \"B3 — …\"");

        [Theory]
        [InlineData("B3 — Rodapé da tela", "feature/b3-rodape", "opened")]
        [InlineData("Rodape com o flag B3", "feature/b30-outra", "opened")]
        [InlineData("Rodape com o flag B3", "feature/b3-rodape", "closed")]
        public void Sem_motivo_nao_avisa(string titulo, string branch, string estado)
            => Montar(titulo, branch, estado).Aviso.Should().BeNull();
    }
}
