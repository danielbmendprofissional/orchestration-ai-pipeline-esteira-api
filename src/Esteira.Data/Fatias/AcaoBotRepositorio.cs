using Esteira.Application.Interfaces.Fatias;
using Esteira.Data.Common.Persistence;
using Esteira.Domain.Fatias;
using Microsoft.EntityFrameworkCore;

namespace Esteira.Data.Fatias
{
    public sealed class AcaoBotRepositorio(EsteiraContext contexto) : IAcaoBotRepositorio
    {
        public Task<AcaoBotEntity?> ObterAsync(long id, CancellationToken cancellationToken = default)
            => contexto.Set<AcaoBotEntity>().FirstOrDefaultAsync(a => a.Id == id, cancellationToken);

        public Task<AcaoBotEntity?> ObterPorPublicIdAsync(Guid publicId, CancellationToken cancellationToken = default)
            => contexto.Set<AcaoBotEntity>().FirstOrDefaultAsync(a => a.PublicId == publicId, cancellationToken);

        public Task<AcaoBotEntity?> ObterPorChaveAsync(string chaveIdempotencia, CancellationToken cancellationToken = default)
            => contexto.Set<AcaoBotEntity>().FirstOrDefaultAsync(a => a.ChaveIdempotencia == chaveIdempotencia, cancellationToken);

        public async Task<IReadOnlyList<AcaoBotEntity>> ListarDaFatiaAsync(long aplicacaoId, string fatiaCodigo, CancellationToken cancellationToken = default)
            => await contexto.Set<AcaoBotEntity>().Where(a => a.AplicacaoId == aplicacaoId && a.FatiaCodigo == fatiaCodigo)
                .OrderBy(a => a.Id).ToListAsync(cancellationToken);

        public async Task<IReadOnlyList<AcaoBotEntity>> ListarDoHotfixAsync(long pedidoDeHotfixId, CancellationToken cancellationToken = default)
            => await contexto.Set<AcaoBotEntity>().Where(a => a.PedidoDeHotfixId == pedidoDeHotfixId)
                .OrderBy(a => a.Id).ToListAsync(cancellationToken);

        public async Task<IReadOnlyList<AcaoBotEntity>> ListarEmExecucaoPorTipoAsync(TipoAcaoBot tipo, CancellationToken cancellationToken = default)
            => await contexto.Set<AcaoBotEntity>()
                .Where(a => a.Tipo == tipo && a.Estado == EstadoAcaoBot.Executando)
                .OrderBy(a => a.Id).ToListAsync(cancellationToken);

        public async Task<IReadOnlyList<AcaoBotEntity>> ListarPedidasPorTipoAsync(TipoAcaoBot tipo, CancellationToken cancellationToken = default)
            => await contexto.Set<AcaoBotEntity>()
                .Where(a => a.Tipo == tipo && a.Estado == EstadoAcaoBot.Pedida)
                .OrderBy(a => a.Id).ToListAsync(cancellationToken);

        public Task<bool> ExisteEmCursoDoProjetoAsync(long projetoId, TipoAcaoBot tipo, CancellationToken cancellationToken = default)
            => contexto.Set<AcaoBotEntity>().AnyAsync(a => a.ProjetoId == projetoId && a.Tipo == tipo
                && (a.Estado == EstadoAcaoBot.Pedida || a.Estado == EstadoAcaoBot.Executando), cancellationToken);

        public Task<int> ContarDoFluxoAsync(long fluxoId, TipoAcaoBot tipo, CancellationToken cancellationToken = default)
            => contexto.Set<AcaoBotEntity>().CountAsync(a => a.FluxoId == fluxoId && a.Tipo == tipo, cancellationToken);

        public Task<AcaoBotEntity?> ObterReexecucaoConfirmadaPorPipelineAsync(long projetoId, long pipelineId, CancellationToken cancellationToken = default)
            => contexto.Set<AcaoBotEntity>().FirstOrDefaultAsync(a => a.Tipo == TipoAcaoBot.Reexecutar && a.Estado == EstadoAcaoBot.Confirmada
                && a.ProjetoId == projetoId && a.PipelineId == pipelineId, cancellationToken);

        public Task<AcaoBotEntity?> ObterRotularPorPipelineAsync(long projetoId, long pipelineId, CancellationToken cancellationToken = default)
            => contexto.Set<AcaoBotEntity>().OrderBy(a => a.Id).FirstOrDefaultAsync(a => a.Tipo == TipoAcaoBot.Rotular
                && a.ProjetoId == projetoId && a.PipelineId == pipelineId, cancellationToken);

        public Task<AcaoBotEntity?> ObterEmExecucaoDoFluxoAsync(long fluxoId, TipoAcaoBot tipo, CancellationToken cancellationToken = default)
            => contexto.Set<AcaoBotEntity>().OrderByDescending(a => a.Id).FirstOrDefaultAsync(
                a => a.FluxoId == fluxoId && a.Tipo == tipo && a.Estado == EstadoAcaoBot.Executando, cancellationToken);

        public Task<AcaoBotEntity?> ObterPorPipelineAsync(long projetoId, long pipelineId, TipoAcaoBot tipo, CancellationToken cancellationToken = default)
            => contexto.Set<AcaoBotEntity>().OrderBy(a => a.Id).FirstOrDefaultAsync(
                a => a.Tipo == tipo && a.ProjetoId == projetoId && a.PipelineId == pipelineId, cancellationToken);

        public async Task<IReadOnlyList<AcaoBotEntity>> ListarDependentesAsync(long acaoId, CancellationToken cancellationToken = default)
            => await contexto.Set<AcaoBotEntity>().Where(a => a.DependeDeAcaoId == acaoId).OrderBy(a => a.Id).ToListAsync(cancellationToken);

        // hashtextextended do Postgres: hash estável de 64 bits, sem depender de GetHashCode do .NET.
        public async Task TravarFatiaAsync(long aplicacaoId, string fatiaCodigo, CancellationToken cancellationToken = default)
        {
            var chave = $"acao-bot:{aplicacaoId}:{fatiaCodigo.ToUpperInvariant()}";
            await contexto.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({chave}, 0))", cancellationToken);
        }

        public async Task AdicionarAsync(AcaoBotEntity acao, CancellationToken cancellationToken = default)
            => await contexto.Set<AcaoBotEntity>().AddAsync(acao, cancellationToken);
    }
}
