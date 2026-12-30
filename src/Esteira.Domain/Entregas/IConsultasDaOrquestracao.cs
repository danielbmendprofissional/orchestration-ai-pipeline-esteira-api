using Esteira.Domain.Aplicacoes;

namespace Esteira.Domain.Entregas
{
    // E4.4: leituras (com tracking, na transação de quem decide) que a orquestração precisa e que não cabem no repositório da Entrega.
    // Quem está parado: Fluxo e Entrega (PublicId, vão na mensagem ao humano), o Projeto, o Ambiente da Etapa (hml/producao) e o estado dela.
    public sealed record FluxoParado(Guid EntregaPublicId, Guid FluxoPublicId, long ProjetoId, AmbienteDeploy Ambiente, EstadoEtapa Estado);

    public interface IConsultasDaOrquestracao
    {
        // ADR-0028: Entregas Abertas, com mais de um Fluxo, em que o qa de algum Fluxo vivo ainda não começou.
        Task<IReadOnlyList<EntregaEntity>> ListarEntregasAbertasComQaNaoIniciadoAsync(CancellationToken cancellationToken = default);

        // Entregas Abertas (com Fluxos e Etapas) que têm Fluxo vivo do Projeto com Id menor que `ateFluxoId`: candidatas a Superado no qa.
        Task<IReadOnlyList<EntregaEntity>> ListarEntregasAbertasComFluxosAnterioresAsync(long projetoId, long ateFluxoId, CancellationToken cancellationToken = default);

        // Todas as ocupações da produção (qualquer Projeto), sem tracking: base da varredura de reconciliação.
        Task<IReadOnlyList<OcupacaoAmbienteEntity>> ListarOcupacoesDaProducaoAsync(CancellationToken cancellationToken = default);

        // Quem abriu a Entrega do Fluxo: o ator do bot quando a decisão vem de uma pipeline (esteira-abrir, webhook). Nulo: Fluxo inexistente.
        Task<long?> ObterAbertaPorDoFluxoAsync(long fluxoId, CancellationToken cancellationToken = default);

        // E4.7 (critério 23): Fluxo vivo (Entrega Aberta, não Superado) de algum dos Projetos com a Etapa `hml` ou `prd` em `falhou` ou `bloqueada`.
        // Nulo: nenhum parado. Sem tracking.
        Task<FluxoParado?> ObterFluxoParadoAsync(IReadOnlyCollection<long> projetoIds, CancellationToken cancellationToken = default);

        // E4.8: a Etapa já tem algum Deploy `concluido` (evidência de que a imagem foi construída e chegou a um Destino). Sem tracking.
        Task<bool> TemDeployConcluidoAsync(long etapaFluxoId, CancellationToken cancellationToken = default);
    }
}
