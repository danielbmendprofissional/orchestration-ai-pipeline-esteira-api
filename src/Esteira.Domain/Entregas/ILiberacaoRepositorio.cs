namespace Esteira.Domain.Entregas
{
    // E7: escrita da Liberação da Fatia e leitura do estado dos flags (EsteiraContext). A unicidade AplicacaoId+CodigoFatia é o índice
    // único do banco; a violação sobe no SaveChanges do UnitOfWork.
    // E7.5: o Fluxo vigente do Projeto em produção (o último com a prd concluida, não Superado) e quem abriu a Entrega (o pedinte da leitura).
    public sealed record FluxoVigenteDeProducao(long AplicacaoId, long FluxoId, long PessoaId);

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

        // E7.5: as linhas de flag de produção do Projeto com o estado da aplicação (sem rastreio), base da comparação com o cluster.
        Task<IReadOnlyList<FlagParaLeitura>> ListarFlagsParaLeituraAsync(long projetoId, CancellationToken cancellationToken = default);

        // E7.5: Projetos com alguma linha em FlagDoAmbiente (os que o leitor de divergência percorre).
        Task<IReadOnlyList<long>> ListarProjetosComFlagAsync(CancellationToken cancellationToken = default);

        // E7.5: o Fluxo vigente em produção do Projeto; nulo se nenhum chegou lá.
        Task<FluxoVigenteDeProducao?> ObterFluxoVigenteEmProducaoAsync(long projetoId, CancellationToken cancellationToken = default);

        // E7.5, com rastreio: a DivergenciaDeFlag aberta (ResolvidaEm nulo) da Fatia no Projeto, em produção.
        Task<DivergenciaDeFlagEntity?> ObterDivergenciaAbertaAsync(long projetoId, string codigoFatia, CancellationToken cancellationToken = default);

        Task AdicionarDivergenciaAsync(DivergenciaDeFlagEntity divergencia, CancellationToken cancellationToken = default);
    }
}
