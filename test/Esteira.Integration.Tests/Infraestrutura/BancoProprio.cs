namespace Esteira.Integration.Tests.Infraestrutura
{
    // Fixture de classe: um banco só dela. No banco compartilhado, o delivery service de qualquer host entrega e apaga as linhas do outbox do teste,
    // e o leitor periódico de qualquer host pede/conclui leituras no lugar dele.
    public sealed class BancoProprio(InfraestruturaFixture compartilhada) : IAsyncLifetime
    {
        public InfraestruturaFixture Infra { get; private set; } = default!;

        public async ValueTask InitializeAsync() => Infra = await compartilhada.ComBancoProprioAsync();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
