using Esteira.Data.Common.Persistence;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
using Microsoft.EntityFrameworkCore;

namespace Esteira.Data.Entregas
{
    // E7: escrita da Liberação da Fatia (EsteiraContext). A unicidade AplicacaoId+CodigoFatia é o índice único; a violação sobe no
    // SaveChanges do UnitOfWork (nunca aqui, que não grava).
    public sealed class LiberacaoRepositorio(EsteiraContext contexto) : ILiberacaoRepositorio
    {
        public Task<LiberacaoDaFatiaEntity?> ObterAsync(long aplicacaoId, string codigoFatia, CancellationToken cancellationToken = default)
        {
            var codigo = codigoFatia.Trim().ToUpperInvariant();
            return contexto.Set<LiberacaoDaFatiaEntity>().FirstOrDefaultAsync(l => l.AplicacaoId == aplicacaoId && l.CodigoFatia == codigo, cancellationToken);
        }

        public async Task AdicionarAsync(LiberacaoDaFatiaEntity liberacao, CancellationToken cancellationToken = default)
            => await contexto.Set<LiberacaoDaFatiaEntity>().AddAsync(liberacao, cancellationToken);

        public Task<FlagDoAmbienteEntity?> ObterFlagAsync(long projetoId, string codigoFatia, CancellationToken cancellationToken = default)
        {
            var codigo = codigoFatia.Trim().ToUpperInvariant();
            return contexto.Set<FlagDoAmbienteEntity>().FirstOrDefaultAsync(
                f => f.ProjetoId == projetoId && f.Ambiente == AmbienteDeploy.Producao && f.CodigoFatia == codigo, cancellationToken);
        }

        public async Task AdicionarFlagAsync(FlagDoAmbienteEntity flag, CancellationToken cancellationToken = default)
            => await contexto.Set<FlagDoAmbienteEntity>().AddAsync(flag, cancellationToken);

        public Task<EntregaEntity?> ObterEntregaAsync(long entregaId, CancellationToken cancellationToken = default)
            => contexto.Set<EntregaEntity>()
                .Include(e => e.Fluxos).ThenInclude(f => f.Fatias)
                .Include(e => e.Fluxos).ThenInclude(f => f.Etapas)
                .AsSplitQuery()
                .FirstOrDefaultAsync(e => e.Id == entregaId, cancellationToken);

        public Task<EntregaEntity?> ObterEntregaDoFluxoAsync(long fluxoId, CancellationToken cancellationToken = default)
            => contexto.Set<EntregaEntity>()
                .Include(e => e.Fluxos).ThenInclude(f => f.Fatias)
                .Include(e => e.Fluxos).ThenInclude(f => f.Etapas)
                .AsSplitQuery()
                .FirstOrDefaultAsync(e => e.Fluxos.Any(f => f.Id == fluxoId), cancellationToken);

        public async Task<IReadOnlyList<LiberacaoDaFatiaEntity>> ListarDaEntregaAsync(long entregaId, CancellationToken cancellationToken = default)
            => await contexto.Set<LiberacaoDaFatiaEntity>().Where(l => l.EntregaId == entregaId).OrderBy(l => l.CodigoFatia).ToListAsync(cancellationToken);

        public async Task<IReadOnlyList<FlagDeProducao>> ListarFlagsDeProducaoAsync(long projetoId, CancellationToken cancellationToken = default)
            => await contexto.Set<FlagDoAmbienteEntity>().AsNoTracking()
                .Where(f => f.ProjetoId == projetoId && f.Ambiente == AmbienteDeploy.Producao)
                .OrderBy(f => f.CodigoFatia)
                .Select(f => new FlagDeProducao(f.CodigoFatia, f.Ligado))
                .ToListAsync(cancellationToken);

        public async Task<IReadOnlyList<FlagParaLeitura>> ListarFlagsParaLeituraAsync(long projetoId, CancellationToken cancellationToken = default)
            => await contexto.Set<FlagDoAmbienteEntity>().AsNoTracking()
                .Where(f => f.ProjetoId == projetoId && f.Ambiente == AmbienteDeploy.Producao)
                .OrderBy(f => f.CodigoFatia)
                .Select(f => new FlagParaLeitura(f.CodigoFatia, f.Ligado, f.Estado, f.AtualizadoEm))
                .ToListAsync(cancellationToken);

        public async Task<IReadOnlyList<long>> ListarProjetosComFlagAsync(CancellationToken cancellationToken = default)
            => await contexto.Set<FlagDoAmbienteEntity>().AsNoTracking()
                .Where(f => f.Ambiente == AmbienteDeploy.Producao).Select(f => f.ProjetoId).Distinct().OrderBy(id => id).ToListAsync(cancellationToken);

        public async Task<FluxoVigenteDeProducao?> ObterFluxoVigenteEmProducaoAsync(long projetoId, CancellationToken cancellationToken = default)
            => await (from f in contexto.Set<FluxoEntity>().AsNoTracking()
                      join e in contexto.Set<EntregaEntity>().AsNoTracking() on f.EntregaId equals e.Id
                      where f.ProjetoId == projetoId && f.SuperadoEm == null && f.RevertidoEm == null && f.CanceladoEm == null && f.Sha != null
                            && contexto.Set<EtapaFluxoEntity>().Any(x => x.FluxoId == f.Id && x.Etapa == EtapaDoFluxo.Prd && x.Estado == EstadoEtapa.Concluido)
                      orderby f.Id descending
                      select new FluxoVigenteDeProducao(e.AplicacaoId, f.Id, e.AbertaPorPessoaId)).FirstOrDefaultAsync(cancellationToken);

        public Task<DivergenciaDeFlagEntity?> ObterDivergenciaAbertaAsync(long projetoId, string codigoFatia, CancellationToken cancellationToken = default)
        {
            var codigo = codigoFatia.Trim().ToUpperInvariant();
            return contexto.Set<DivergenciaDeFlagEntity>().FirstOrDefaultAsync(
                d => d.ProjetoId == projetoId && d.Ambiente == AmbienteDeploy.Producao && d.CodigoFatia == codigo && d.ResolvidaEm == null, cancellationToken);
        }

        public async Task AdicionarDivergenciaAsync(DivergenciaDeFlagEntity divergencia, CancellationToken cancellationToken = default)
            => await contexto.Set<DivergenciaDeFlagEntity>().AddAsync(divergencia, cancellationToken);
    }
}
