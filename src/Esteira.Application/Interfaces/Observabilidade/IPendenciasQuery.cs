namespace Esteira.Application.Interfaces.Observabilidade
{
    // Trabalho parado (O1): Ações do bot pedidas ou executando e mensagens que o outbox ainda não entregou.
    public sealed record Pendencias(int AcoesBot, DateTime? AcaoBotMaisAntiga, int Outbox, DateTime? OutboxMaisAntiga);

    public interface IPendenciasQuery
    {
        Task<Pendencias> ObterAsync(CancellationToken cancellationToken);
    }
}
