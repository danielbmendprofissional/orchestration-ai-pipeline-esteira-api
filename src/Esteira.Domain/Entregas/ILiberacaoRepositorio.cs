namespace Esteira.Domain.Entregas
{
    // E7: escrita da Liberação da Fatia e leitura do estado dos flags (EsteiraContext). A unicidade AplicacaoId+CodigoFatia é o índice
    // único do banco; a violação sobe no SaveChanges do UnitOfWork.
    public interface ILiberacaoRepositorio
    {
        // Com rastreio. Código em maiúsculo.
        Task<LiberacaoDaFatiaEntity?> ObterAsync(long aplicacaoId, string codigoFatia, CancellationToken cancellationToken = default);

        Task AdicionarAsync(LiberacaoDaFatiaEntity liberacao, CancellationToken cancellationToken = default);

        // A Entrega com todos os Fluxos, Fatias e Etapas (tracking).
        Task<EntregaEntity?> ObterEntregaAsync(long entregaId, CancellationToken cancellationToken = default);

        // Com rastreio: a linha do flag de produção da Fatia no Projeto (código em maiúsculo).
        Task<FlagDoAmbienteEntity?> ObterFlagAsync(long projetoId, string codigoFatia, CancellationToken cancellationToken = default);

        Task AdicionarFlagAsync(FlagDoAmbienteEntity flag, CancellationToken cancellationToken = default);

        // A Entrega (como ObterEntregaAsync) a que o Fluxo pertence; nula se o Fluxo não existe. Webhook da pipeline de liberacao.
        Task<EntregaEntity?> ObterEntregaDoFluxoAsync(long fluxoId, CancellationToken cancellationToken = default);

        // Com rastreio: todas as Liberações de Fatia da Entrega (base do cálculo do estado da Entrega).
        Task<IReadOnlyList<LiberacaoDaFatiaEntity>> ListarDaEntregaAsync(long entregaId, CancellationToken cancellationToken = default);

        // O que o banco guarda como flag de produção do Projeto (sem rastreio).
        Task<IReadOnlyList<FlagDeProducao>> ListarFlagsDeProducaoAsync(long projetoId, CancellationToken cancellationToken = default);
    }
}
