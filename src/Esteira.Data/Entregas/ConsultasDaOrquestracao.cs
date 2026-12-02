using Esteira.Domain.Aplicacoes;
using Esteira.Data.Common.Persistence;
using Esteira.Domain.Entregas;
using Microsoft.EntityFrameworkCore;

namespace Esteira.Data.Entregas
{
    public sealed class ConsultasDaOrquestracao(EsteiraContext contexto) : IConsultasDaOrquestracao
    {
        public async Task<IReadOnlyList<EntregaEntity>> ListarEntregasAbertasComFluxosAnterioresAsync(long projetoId, long ateFluxoId, CancellationToken cancellationToken = default)
            => await contexto.Set<EntregaEntity>()
                .Include(e => e.Fluxos).ThenInclude(f => f.Etapas)
                .Include(e => e.Fluxos).ThenInclude(f => f.Fatias)
                .AsSplitQuery()
                .Where(e => e.Situacao == SituacaoEntrega.Aberta
                    && e.Fluxos.Any(f => f.ProjetoId == projetoId && f.Id < ateFluxoId && f.SuperadoEm == null))
                .OrderBy(e => e.Id)
                .ToListAsync(cancellationToken);

        public async Task<IReadOnlyList<OcupacaoAmbienteEntity>> ListarOcupacoesDaProducaoAsync(CancellationToken cancellationToken = default)
            => await contexto.Set<OcupacaoAmbienteEntity>().AsNoTracking()
                .Where(o => o.Ambiente == AmbienteDeploy.Producao)
                .OrderBy(o => o.Id)
                .ToListAsync(cancellationToken);

        public async Task<long?> ObterAbertaPorDoFluxoAsync(long fluxoId, CancellationToken cancellationToken = default)
            => await contexto.Set<FluxoEntity>().AsNoTracking()
                .Where(f => f.Id == fluxoId)
                .Join(contexto.Set<EntregaEntity>(), f => f.EntregaId, e => e.Id, (f, e) => (long?)e.AbertaPorPessoaId)
                .FirstOrDefaultAsync(cancellationToken);
    }
}
