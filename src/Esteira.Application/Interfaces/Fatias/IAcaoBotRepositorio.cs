using Esteira.Domain.Fatias;

namespace Esteira.Application.Interfaces.Fatias
{
    // Escrita das Ações do bot (EsteiraContext). A chave de idempotência é única no banco.
    public interface IAcaoBotRepositorio
    {
        Task<AcaoBotEntity?> ObterAsync(long id, CancellationToken cancellationToken = default);

        // Pelo PublicId que o executor recebe na mensagem AcaoBotPedida.
        Task<AcaoBotEntity?> ObterPorPublicIdAsync(Guid publicId, CancellationToken cancellationToken = default);

        Task<AcaoBotEntity?> ObterPorChaveAsync(string chaveIdempotencia, CancellationToken cancellationToken = default);

        // Todas as Ações da Fatia na Aplicação (qualquer tipo e estado), com tracking: base da tentativa e das regras de recusa.
        Task<IReadOnlyList<AcaoBotEntity>> ListarDaFatiaAsync(long aplicacaoId, string fatiaCodigo, CancellationToken cancellationToken = default);

        // Ações de um tipo em `executando` (base da consulta periódica da pipeline do `abrir-review`).
        Task<IReadOnlyList<AcaoBotEntity>> ListarEmExecucaoPorTipoAsync(TipoAcaoBot tipo, CancellationToken cancellationToken = default);

        // Trava de transação (pg_advisory_xact_lock) por Aplicação+Fatia: serializa os pedidos de Ação da mesma Fatia.
        // Só vale dentro de uma transação aberta; solta no commit/rollback. Chamar antes de reler as Ações da Fatia.
        Task TravarFatiaAsync(long aplicacaoId, string fatiaCodigo, CancellationToken cancellationToken = default);

        // A Ação `reexecutar` Confirmada cuja pipeline (a nova) é esta, no Projeto: o webhook solta a trava quando ela termina ruim.
        Task<AcaoBotEntity?> ObterReexecucaoConfirmadaPorPipelineAsync(long projetoId, long pipelineId, CancellationToken cancellationToken = default);

        // E4b.5: a Ação `rotular` (qualquer estado) que guardou esta pipeline, só entre as do Projeto. Webhook do `rotulo`.
        Task<AcaoBotEntity?> ObterRotularPorPipelineAsync(long projetoId, long pipelineId, CancellationToken cancellationToken = default);

        Task AdicionarAsync(AcaoBotEntity acao, CancellationToken cancellationToken = default);
    }
}
