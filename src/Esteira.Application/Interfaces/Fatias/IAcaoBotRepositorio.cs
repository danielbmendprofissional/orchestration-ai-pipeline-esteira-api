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

        // E3c: as Ações da MR de um pedido de hotfix (qualquer tipo e estado), com tracking.
        Task<IReadOnlyList<AcaoBotEntity>> ListarDoHotfixAsync(long pedidoDeHotfixId, CancellationToken cancellationToken = default);

        // Ações de um tipo em `executando` (base da consulta periódica da pipeline do `abrir-review`).
        Task<IReadOnlyList<AcaoBotEntity>> ListarEmExecucaoPorTipoAsync(TipoAcaoBot tipo, CancellationToken cancellationToken = default);

        // Ações de um tipo em `pedida` (E7.5 review: a leitura de flags cuja mensagem se perdeu não pode bloquear o Projeto para sempre).
        Task<IReadOnlyList<AcaoBotEntity>> ListarPedidasPorTipoAsync(TipoAcaoBot tipo, CancellationToken cancellationToken = default);

        // Trava de transação (pg_advisory_xact_lock) por Aplicação+Fatia: serializa os pedidos de Ação da mesma Fatia.
        // Só vale dentro de uma transação aberta; solta no commit/rollback. Chamar antes de reler as Ações da Fatia.
        Task TravarFatiaAsync(long aplicacaoId, string fatiaCodigo, CancellationToken cancellationToken = default);

        // A Ação `reexecutar` Confirmada cuja pipeline (a nova) é esta, no Projeto: o webhook solta a trava quando ela termina ruim.
        Task<AcaoBotEntity?> ObterReexecucaoConfirmadaPorPipelineAsync(long projetoId, long pipelineId, CancellationToken cancellationToken = default);

        // E4b.5: a Ação `rotular` (qualquer estado) que guardou esta pipeline, só entre as do Projeto. Webhook do `rotulo`.
        Task<AcaoBotEntity?> ObterRotularPorPipelineAsync(long projetoId, long pipelineId, CancellationToken cancellationToken = default);

        // E7: a Ação do Fluxo do tipo dado em `executando` (a que o esteira-abrir de liberacao/flag exige), nula se não há.
        Task<AcaoBotEntity?> ObterEmExecucaoDoFluxoAsync(long fluxoId, TipoAcaoBot tipo, CancellationToken cancellationToken = default);

        // E7: a Ação do tipo dado (qualquer estado) que guardou esta pipeline, só entre as do Projeto. Webhook da pipeline de liberacao/flag.
        Task<AcaoBotEntity?> ObterPorPipelineAsync(long projetoId, long pipelineId, TipoAcaoBot tipo, CancellationToken cancellationToken = default);

        // E7: as Ações que dependem desta (DependeDeAcaoId), com tracking: a do Projeto dependente da Liberação.
        Task<IReadOnlyList<AcaoBotEntity>> ListarDependentesAsync(long acaoId, CancellationToken cancellationToken = default);

        // E7.5: há Ação do tipo dado do Projeto ainda pedida ou executando (a leitura em curso: o leitor não pede outra).
        Task<bool> ExisteEmCursoDoProjetoAsync(long projetoId, TipoAcaoBot tipo, CancellationToken cancellationToken = default);

        // E7.5: quantas Ações do tipo dado o Fluxo já teve (qualquer estado), numa consulta só. É o ponto de partida da próxima tentativa da chave.
        Task<int> ContarDoFluxoAsync(long fluxoId, TipoAcaoBot tipo, CancellationToken cancellationToken = default);

        Task AdicionarAsync(AcaoBotEntity acao, CancellationToken cancellationToken = default);
    }
}
