using Esteira.Application.Entregas.Liberacao;
using Esteira.Data.Common.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Esteira.Data.Entregas
{
    // E8b.4: advisory lock de sessão `pg_try_advisory_lock` por Fatia (não espera): quem não pega o lock pula a Fatia na passada. Mantém a conexão
    // aberta até soltar; se a conexão cair, o Postgres solta o lock.
    public sealed class TravaDoLembrete(EsteiraContext contexto) : ITravaDoLembrete
    {
        public async Task<IAsyncDisposable?> TentarTravarAsync(string chave, CancellationToken cancellationToken = default)
        {
            await contexto.Database.OpenConnectionAsync(cancellationToken);
            try
            {
                var pegou = await contexto.Database.SqlQuery<bool>($"SELECT pg_try_advisory_lock(hashtextextended({chave}, 0)) AS \"Value\"")
                    .SingleAsync(cancellationToken);
                if (!pegou)
                {
                    await contexto.Database.CloseConnectionAsync();
                    return null;
                }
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
                    await contexto.Database.ExecuteSqlAsync($"SELECT pg_advisory_unlock(hashtextextended({chave}, 0))", CancellationToken.None);
                }
                finally
                {
                    await contexto.Database.CloseConnectionAsync();
                }
            }
        }
    }
}
