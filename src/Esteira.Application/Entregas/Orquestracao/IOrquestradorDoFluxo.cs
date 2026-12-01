using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;

namespace Esteira.Application.Entregas.Orquestracao
{
    // Quem decide (a Aplicação da Entrega e a pessoa que pediu): vai na Ação do bot e na auditoria.
    public sealed record ContextoDaOrquestracao(long AplicacaoId, long PessoaId);

    // E4.3 (spec 06): reserva da ocupação, fila FIFO e Ações `promover`/`disparar-fluxo`. Serviço de aplicação chamado DENTRO da
    // transação de quem decide (aprovar, confirmar, Atalho, Substituir), nunca do controller. Com Features:E4 desligada é inerte.
    public interface IOrquestradorDoFluxo
    {
        // Features:E4 ligada. Quem decide só abre a transação da orquestração quando for true.
        bool Ativo { get; }

        // `qa` aprovado: reserva o hml e pede `promover`, ou entra na fila do hml se ocupado. Outra Etapa/estado: nada.
        Task<Result> AoAprovarAsync(ContextoDaOrquestracao contexto, FluxoEntity fluxo, EtapaFluxoEntity etapa, CancellationToken cancellationToken = default);

        // Produção confirmada: reserva a produção (libera o hml do Fluxo e promove a fila do hml) e pede `promover`,
        // ou `disparar-fluxo` em production quando qa e hml foram puladas (Atalho). Ocupada: entra na fila da produção.
        Task<Result> AoConfirmarProducaoAsync(ContextoDaOrquestracao contexto, FluxoEntity fluxo, CancellationToken cancellationToken = default);

        // Libera a ocupação do Projeto×Ambiente e promove o primeiro da fila (reserva + Ação). Fila vazia: só libera.
        Task<Result> AoLiberarAsync(ContextoDaOrquestracao contexto, long projetoId, AmbienteDeploy ambiente, CancellationToken cancellationToken = default);

        // O hml do Fluxo ficou reprovada/pulada (reprovar, Atalho): solta o que ele ocupa ou espera no hml e promove a fila.
        Task<Result> AoSairDoHmlAsync(ContextoDaOrquestracao contexto, FluxoEntity fluxo, CancellationToken cancellationToken = default);

        // E4.4 (critério 11): o `esteira-abrir` do qa registrou o Artefato do `novoFluxo`: os Fluxos mais velhos do Projeto com o qa não aprovado
        // ficam Superados (cancelar-pipeline + tag), soltam ocupação/fila, e a Entrega encerra quando todos os Fluxos dela estão Superados.
        Task<Result> AoSuperarAsync(ContextoDaOrquestracao contexto, FluxoEntity novoFluxo, CancellationToken cancellationToken = default);

        // Substituir (hml): o Fluxo precisa estar na fila do hml; o ocupante vira Superado e este Fluxo entra.
        Task<Result> SubstituirAsync(ContextoDaOrquestracao contexto, FluxoEntity fluxo, CancellationToken cancellationToken = default);
    }

    public static class OrquestracaoErros
    {
        public static readonly Erro NaoEstaNaFila = new("fluxo.nao-esta-na-fila", "O Fluxo não está na fila do hml.", TipoErro.Conflict);
    }
}
