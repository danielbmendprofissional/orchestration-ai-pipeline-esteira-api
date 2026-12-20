namespace Esteira.Application.Interfaces.Fatias
{
    // E1a: em que Entrega aberta cada Fatia está (Entrega `Aberta`, Fluxo não Superado). Chave = código da Fatia em maiúsculo;
    // valor = PublicId da Entrega. Fatia fora de Entrega aberta não aparece. Leitura (EsteiraReadContext).
    public interface IEntregasDasFatiasQuery
    {
        Task<IReadOnlyDictionary<string, Guid>> ListarAsync(Guid aplicacaoPublicId, CancellationToken cancellationToken = default);
    }
}
