using Esteira.Data.Common.Persistence;
using Esteira.Domain.Entregas;
using Microsoft.EntityFrameworkCore;

namespace Esteira.Data.Entregas
{
    public sealed class EntregaRepositorio(EsteiraContext contexto) : IEntregaRepositorio
    {
        public async Task AdicionarAsync(EntregaEntity entrega, CancellationToken cancellationToken = default)
            => await contexto.Set<EntregaEntity>().AddAsync(entrega, cancellationToken);

        public Task<EntregaEntity?> ObterPorPublicIdAsync(Guid entregaPublicId, CancellationToken cancellationToken = default)
            => contexto.Set<EntregaEntity>()
                .Include(e => e.Fluxos).ThenInclude(f => f.Fatias)
                .Include(e => e.Fluxos).ThenInclude(f => f.Etapas)
                .AsSplitQuery()
                .FirstOrDefaultAsync(e => e.PublicId == entregaPublicId, cancellationToken);

        public Task<FluxoEntity?> ObterFluxoPorPublicIdAsync(Guid fluxoPublicId, CancellationToken cancellationToken = default)
            => contexto.Set<FluxoEntity>()
                .Include(f => f.Fatias)
                .Include(f => f.Etapas)
                .AsSplitQuery()
                .FirstOrDefaultAsync(f => f.PublicId == fluxoPublicId, cancellationToken);

        public Task<bool> FluxoSuperadoNoBancoAsync(long fluxoId, CancellationToken cancellationToken = default)
            => contexto.Set<FluxoEntity>().AsNoTracking().AnyAsync(f => f.Id == fluxoId && (f.SuperadoEm != null || f.CanceladoEm != null), cancellationToken);

        public Task<bool> QaPuladoNoBancoAsync(long fluxoId, CancellationToken cancellationToken = default)
            => contexto.Set<EtapaFluxoEntity>().AsNoTracking().AnyAsync(e => e.FluxoId == fluxoId && e.Etapa == EtapaDoFluxo.Qa && e.Estado == EstadoEtapa.Pulada, cancellationToken);

        public Task<string?> ObterShaGravadoDoFluxoAsync(long fluxoId, CancellationToken cancellationToken = default)
            => contexto.Set<FluxoEntity>().AsNoTracking()
                .Where(f => f.Id == fluxoId)
                .Select(f => f.Sha)
                .FirstOrDefaultAsync(cancellationToken);

        public async Task<EtapaDaPipeline?> ObterEtapaPorPipelineAsync(long projetoId, long pipelineGitLabId, CancellationToken cancellationToken = default)
        {
            var etapas = contexto.Set<EtapaFluxoEntity>();
            var fluxos = contexto.Set<FluxoEntity>().Where(f => f.ProjetoId == projetoId);
            var achada = await etapas
                .Where(e => e.PipelineGitLabId == pipelineGitLabId)
                .Join(fluxos, e => e.FluxoId, f => f.Id, (e, f) => new { Etapa = e, FluxoPublicId = f.PublicId, f.EntregaId })
                .OrderBy(x => x.Etapa.Id)
                .FirstOrDefaultAsync(cancellationToken);
            if (achada is null)
                return null;

            var entregaPublicId = await contexto.Set<EntregaEntity>().AsNoTracking()
                .Where(e => e.Id == achada.EntregaId).Select(e => e.PublicId).FirstAsync(cancellationToken);
            return new EtapaDaPipeline(achada.Etapa, achada.FluxoPublicId, entregaPublicId);
        }

        // Só a Situacao é marcada (mesmo valor): o UPDATE leva o token xmin no WHERE e o PostgreSQL gera outra versão da linha.
        public void TocarEtapa(EtapaFluxoEntity etapa)
            => contexto.Entry(etapa).Property(e => e.Estado).IsModified = true;

        public void Tocar(EntregaEntity entrega)
            => contexto.Entry(entrega).Property(e => e.Situacao).IsModified = true;

        public Task RecarregarAsync(EtapaFluxoEntity etapa, CancellationToken cancellationToken = default)
            => contexto.Entry(etapa).ReloadAsync(cancellationToken);

        public async Task<FluxoParaDisparo?> ObterFluxoParaDisparoAsync(long fluxoId, CancellationToken cancellationToken = default)
        {
            var fluxo = await contexto.Set<FluxoEntity>()
                .Include(f => f.Fatias)
                .Include(f => f.Etapas)
                .AsSplitQuery()
                .FirstOrDefaultAsync(f => f.Id == fluxoId, cancellationToken);
            if (fluxo is null)
                return null;

            var entregaPublicId = await contexto.Set<EntregaEntity>().AsNoTracking()
                .Where(e => e.Id == fluxo.EntregaId).Select(e => e.PublicId).FirstAsync(cancellationToken);
            return new FluxoParaDisparo(fluxo, entregaPublicId);
        }

        public async Task<IReadOnlyList<string>> ListarVersoesDoProjetoAsync(long projetoId, CancellationToken cancellationToken = default)
            => await contexto.Set<FluxoEntity>().AsNoTracking()
                .Where(f => f.ProjetoId == projetoId && f.Versao != null)
                .Select(f => f.Versao!)
                .ToListAsync(cancellationToken);
    }
}
