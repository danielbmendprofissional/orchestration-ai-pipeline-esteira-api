using Esteira.Domain.Aplicacoes;
using Esteira.Data.Common.Persistence;
using Esteira.Domain.Entregas;
using Microsoft.EntityFrameworkCore;

namespace Esteira.Data.Entregas
{
    public sealed class ConsultasDaOrquestracao(EsteiraContext contexto) : IConsultasDaOrquestracao
    {
        public async Task<IReadOnlyList<EntregaEntity>> ListarEntregasAbertasComQaNaoIniciadoAsync(CancellationToken cancellationToken = default)
            => await contexto.Set<EntregaEntity>()
                .Include(e => e.Fluxos).ThenInclude(f => f.Etapas)
                .Where(e => e.Situacao == SituacaoEntrega.Aberta && e.Fluxos.Count > 1
                    && e.Fluxos.Any(f => f.Etapas.Any(x => x.Etapa == EtapaDoFluxo.Qa && x.Estado == EstadoEtapa.NaoIniciado)))
                .AsSplitQuery()
                .ToListAsync(cancellationToken);

        public async Task<IReadOnlyList<EntregaEntity>> ListarEntregasAbertasComFluxosAnterioresAsync(long projetoId, long ateFluxoId, CancellationToken cancellationToken = default)
            => await contexto.Set<EntregaEntity>()
                .Include(e => e.Fluxos).ThenInclude(f => f.Etapas)
                .Include(e => e.Fluxos).ThenInclude(f => f.Fatias)
                .AsSingleQuery() // X8: um retrato só; dividida, uma gravação no meio deixa Fluxo sem Etapas
                .Where(e => e.Situacao == SituacaoEntrega.Aberta
                    && e.Fluxos.Any(f => f.ProjetoId == projetoId && f.Id < ateFluxoId && f.SuperadoEm == null && f.CanceladoEm == null))
                .OrderBy(e => e.Id)
                .ToListAsync(cancellationToken);

        public async Task<IReadOnlyList<OcupacaoAmbienteEntity>> ListarOcupacoesDaProducaoAsync(CancellationToken cancellationToken = default)
            => await contexto.Set<OcupacaoAmbienteEntity>().AsNoTracking()
                .Where(o => o.Ambiente == AmbienteDeploy.Producao)
                .OrderBy(o => o.Id)
                .ToListAsync(cancellationToken);

        public async Task<FluxoParado?> ObterFluxoParadoAsync(IReadOnlyCollection<long> projetoIds, CancellationToken cancellationToken = default)
        {
            var ids = projetoIds.ToArray();
            var linha = await (
                from etapa in contexto.Set<EtapaFluxoEntity>().AsNoTracking()
                join fluxo in contexto.Set<FluxoEntity>().AsNoTracking() on etapa.FluxoId equals fluxo.Id
                join entrega in contexto.Set<EntregaEntity>().AsNoTracking() on fluxo.EntregaId equals entrega.Id
                where ids.Contains(fluxo.ProjetoId) && fluxo.SuperadoEm == null && fluxo.CanceladoEm == null && entrega.Situacao == SituacaoEntrega.Aberta
                    && (etapa.Etapa == EtapaDoFluxo.Hml || etapa.Etapa == EtapaDoFluxo.Prd)
                    && (etapa.Estado == EstadoEtapa.Falhou || etapa.Estado == EstadoEtapa.Bloqueada)
                orderby etapa.Id
                select new { EntregaPublicId = entrega.PublicId, FluxoPublicId = fluxo.PublicId, fluxo.ProjetoId, etapa.Etapa, etapa.Estado })
                .FirstOrDefaultAsync(cancellationToken);

            return linha is null
                ? null
                : new FluxoParado(linha.EntregaPublicId, linha.FluxoPublicId, linha.ProjetoId,
                    linha.Etapa == EtapaDoFluxo.Hml ? AmbienteDeploy.Hml : AmbienteDeploy.Producao, linha.Estado);
        }

        public async Task<bool> TemDeployConcluidoAsync(long etapaFluxoId, CancellationToken cancellationToken = default)
            => await contexto.Set<DeployEntity>().AsNoTracking().AnyAsync(d => d.EtapaFluxoId == etapaFluxoId && d.Estado == EstadoDeploy.Concluido, cancellationToken);

        public async Task<long?> ObterAbertaPorDoFluxoAsync(long fluxoId, CancellationToken cancellationToken = default)
            => await contexto.Set<FluxoEntity>().AsNoTracking()
                .Where(f => f.Id == fluxoId)
                .Join(contexto.Set<EntregaEntity>(), f => f.EntregaId, e => e.Id, (f, e) => (long?)e.AbertaPorPessoaId)
                .FirstOrDefaultAsync(cancellationToken);
    }
}
