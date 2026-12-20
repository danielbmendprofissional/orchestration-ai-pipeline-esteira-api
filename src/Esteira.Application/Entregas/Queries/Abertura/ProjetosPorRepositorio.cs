using Esteira.Application.Fatias;

namespace Esteira.Application.Entregas.Queries.Abertura
{
    // Tradução Repositório (coluna do mapa) -> Projetos do cadastro da mesma stack, compartilhada pela leitura da Abertura e pela abertura em si.
    public sealed class ProjetosPorRepositorio
    {
        private ProjetosPorRepositorio(Dictionary<RepositorioFatia, List<Guid>> mapa) => Mapa = mapa;

        public Dictionary<RepositorioFatia, List<Guid>> Mapa { get; }

        public static ProjetosPorRepositorio De(IEnumerable<ProjetoDaAbertura> projetos)
            => new(projetos.Where(p => p.Repositorio is not null)
                .GroupBy(p => p.Repositorio!.Value).ToDictionary(g => g.Key, g => g.Select(p => p.Id).ToList()));

        public IReadOnlyList<Guid> Tocados(IEnumerable<RepositorioFatia> repositorios)
            => repositorios.Distinct().SelectMany(r => Mapa.GetValueOrDefault(r) ?? []).ToList();
    }
}
