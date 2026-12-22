using Esteira.Application.Aguardando.Email;
using Esteira.Data.Common.Persistence;
using Esteira.Domain.Aguardando;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Esteira.Data.Aguardando
{
    // E3b: tabela de envios. Grava direto (o job não passa por command/UnitOfWork), então a violação do índice único (23505) é traduzida aqui:
    // quem perde a corrida recebe `false` e pula, nunca uma exceção (ADR-0009).
    public sealed class EnvioDeAvisoRepositorio(EsteiraContext contexto) : IEnvioDeAvisoRepositorio
    {
        public async Task<EnvioDeAviso?> ObterAsync(string sub, string itemId, CancellationToken cancellationToken = default)
        {
            var e = await contexto.Set<EnvioDeAvisoEntity>().AsNoTracking()
                .FirstOrDefaultAsync(x => x.Sub == sub && x.ItemId == itemId, cancellationToken);
            return e is null ? null : new EnvioDeAviso(e.Sub, e.ItemId, Para(e.Resultado), e.Tentativas);
        }

        public async Task<bool> ReservarAsync(
            string sub, string itemId, string tipo, Guid aplicacaoId, ResultadoDoEnvio inicial, DateTime em, CancellationToken cancellationToken = default)
        {
            var entidade = EnvioDeAvisoEntity.Reservar(sub, itemId, tipo, aplicacaoId, Para(inicial), em);
            contexto.Set<EnvioDeAvisoEntity>().Add(entidade);
            try
            {
                await contexto.SaveChangesAsync(cancellationToken);
                return true;
            }
            catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                contexto.Entry(entidade).State = EntityState.Detached;
                return false;
            }
        }

        public async Task<bool> ReservarNovaTentativaAsync(
            string sub, string itemId, int tentativasAtuais, DateTime em, CancellationToken cancellationToken = default)
        {
            var linhas = await contexto.Set<EnvioDeAvisoEntity>()
                .Where(x => x.Sub == sub && x.ItemId == itemId && x.Resultado == ResultadoDeEnvioDeAviso.Falhou && x.Tentativas == tentativasAtuais)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Tentativas, tentativasAtuais + 1).SetProperty(x => x.EnviadoEm, em), cancellationToken);
            return linhas == 1;
        }

        public async Task DevolverTentativaAsync(string sub, string itemId, int tentativasAtuais, CancellationToken cancellationToken = default)
            => await contexto.Set<EnvioDeAvisoEntity>()
                .Where(x => x.Sub == sub && x.ItemId == itemId && x.Resultado == ResultadoDeEnvioDeAviso.Falhou && x.Tentativas == tentativasAtuais + 1)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Tentativas, tentativasAtuais), cancellationToken);

        public async Task MarcarAsync(string sub, string itemId, ResultadoDoEnvio resultado, DateTime em, CancellationToken cancellationToken = default)
        {
            var novo = Para(resultado);
            await contexto.Set<EnvioDeAvisoEntity>().Where(x => x.Sub == sub && x.ItemId == itemId)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Resultado, novo).SetProperty(x => x.EnviadoEm, em), cancellationToken);
        }

        public async Task DesfazerAsync(string sub, string itemId, CancellationToken cancellationToken = default)
            => await contexto.Set<EnvioDeAvisoEntity>()
                .Where(x => x.Sub == sub && x.ItemId == itemId && x.Resultado == ResultadoDeEnvioDeAviso.Falhou)
                .ExecuteDeleteAsync(cancellationToken);

        private static ResultadoDoEnvio Para(ResultadoDeEnvioDeAviso r) => Enum.Parse<ResultadoDoEnvio>(r.ToString());

        private static ResultadoDeEnvioDeAviso Para(ResultadoDoEnvio r) => Enum.Parse<ResultadoDeEnvioDeAviso>(r.ToString());
    }
}
