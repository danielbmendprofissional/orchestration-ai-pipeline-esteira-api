using Esteira.Domain.Aplicacoes;

namespace Esteira.Domain.Entregas
{
    public interface IFilaAmbienteRepositorio
    {
        // Entradas do Projeto×Ambiente na ordem FIFO (EntrouEm, Id).
        Task<IReadOnlyList<FilaAmbienteEntity>> ListarAsync(long projetoId, AmbienteDeploy ambiente, CancellationToken cancellationToken = default);

        // Marca para gravar no SaveChanges do IUnitOfWork; o índice único FluxoId+Ambiente é quem barra a entrada dupla.
        Task AdicionarAsync(FilaAmbienteEntity entrada, CancellationToken cancellationToken = default);

        // Marca para remoção (sair da fila: promovido, Superado).
        void Remover(FilaAmbienteEntity entrada);
    }
}
