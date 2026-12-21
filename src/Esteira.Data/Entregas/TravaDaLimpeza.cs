using Esteira.Application.Entregas.Liberacao;
using Esteira.Data.Common.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Esteira.Data.Entregas
{
    // Advisory lock de sessão na conexão do contexto do pedido (sem migração). Mantém a conexão aberta até soltar; as transações que o
    // handler abre depois usam a mesma conexão e o lock continua independente delas. Se a conexão cair, o Postgres solta o lock.
    public sealed class TravaDaLimpeza(EsteiraContext contexto) : ITravaDaLimpeza
    {
        public async Task<IAsyncDisposable> TravarAsync(string chave, CancellationToken cancellationToken = default)
        {
            await contexto.Database.OpenConnectionAsync(cancellationToken);
            try
            {
                await contexto.Database.ExecuteSqlAsync($"SELECT pg_advisory_lock(hashtextextended({chave}, 0))", cancellationToken);
            }
            catch
            {
                await contexto.Database.CloseConnectionAsync();
                throw;
            }

            return new Solta(contexto, chave);
        }

        private sealed class Solta(EsteiraContext contexto, string chave) : IAsyncDisposable
        {
            public async ValueTask DisposeAsync()
            {
                try
                {
                    await contexto.Database.ExecuteSqlAsync($"SELECT pg_advisory_unlock(hashtextextended({chave}, 0))");
                }
                finally
                {
                    await contexto.Database.CloseConnectionAsync();
                }
            }
        }
    }
}
