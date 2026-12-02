namespace Esteira.Domain.Entregas
{
    // E4.4: leituras (com tracking, na transação de quem decide) que a orquestração precisa e que não cabem no repositório da Entrega.
    public interface IConsultasDaOrquestracao
    {
        // Entregas Abertas (com Fluxos e Etapas) que têm Fluxo vivo do Projeto com Id menor que `ateFluxoId`: candidatas a Superado no qa.
        Task<IReadOnlyList<EntregaEntity>> ListarEntregasAbertasComFluxosAnterioresAsync(long projetoId, long ateFluxoId, CancellationToken cancellationToken = default);

        // Todas as ocupações da produção (qualquer Projeto), sem tracking: base da varredura de reconciliação.
        Task<IReadOnlyList<OcupacaoAmbienteEntity>> ListarOcupacoesDaProducaoAsync(CancellationToken cancellationToken = default);

        // Quem abriu a Entrega do Fluxo: o ator do bot quando a decisão vem de uma pipeline (esteira-abrir, webhook). Nulo: Fluxo inexistente.
        Task<long?> ObterAbertaPorDoFluxoAsync(long fluxoId, CancellationToken cancellationToken = default);
    }
}
