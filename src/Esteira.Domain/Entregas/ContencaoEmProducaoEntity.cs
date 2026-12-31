using Esteira.Domain.Common.Base;

namespace Esteira.Domain.Entregas
{
    // Resposta guardada de "o commit de merge da MR está contido no commit em produção?". A relação entre dois commits não muda, então a linha
    // nunca é atualizada; outra publicação (ou um rollback) troca o ShaEmProducao e pede uma resposta nova.
    public sealed class ContencaoEmProducaoEntity : EntityBase
    {
        private ContencaoEmProducaoEntity() { }

        public long ProjetoGitLabId { get; private set; }
        public long MrIid { get; private set; }
        public string ShaEmProducao { get; private set; } = default!;
        public bool Contido { get; private set; }

        public static ContencaoEmProducaoEntity Criar(long projetoGitLabId, long mrIid, string shaEmProducao, bool contido)
            => new() { ProjetoGitLabId = projetoGitLabId, MrIid = mrIid, ShaEmProducao = shaEmProducao, Contido = contido };
    }

    public interface IContencaoEmProducaoRepositorio
    {
        // As linhas guardadas para estes commits em produção.
        Task<IReadOnlyList<ContencaoEmProducaoEntity>> ListarAsync(IReadOnlyCollection<string> shasEmProducao, CancellationToken cancellationToken = default);

        // Grava na hora. Outra leitura que gravou a mesma resposta primeiro não é erro.
        Task GravarAsync(IReadOnlyCollection<ContencaoEmProducaoEntity> novas, CancellationToken cancellationToken = default);
    }
}
