using Esteira.Application.Excecoes;
using Esteira.Data.Common.Persistence;
using Esteira.Domain.Analises;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
using Microsoft.EntityFrameworkCore;

namespace Esteira.Data.Excecoes
{
    // Leitura com tracking (EsteiraContext) para a reavaliação da Etapa: a Etapa devolvida é a que o UnitOfWork grava.
    public sealed class ReavaliacaoRepositorio(EsteiraContext contexto) : IReavaliacaoRepositorio
    {
        public async Task<IReadOnlyList<EtapaParaReavaliar>> ListarEtapasBloqueadasPorResultadoAsync(
            long aplicacaoId, IReadOnlyCollection<AmbienteDeploy> ambientes, CancellationToken cancellationToken = default)
        {
            var achadas = await (
                from e in contexto.Set<EtapaFluxoEntity>()
                join f in contexto.Set<FluxoEntity>() on e.FluxoId equals f.Id
                join en in contexto.Set<EntregaEntity>() on f.EntregaId equals en.Id
                where en.AplicacaoId == aplicacaoId && e.Estado == EstadoEtapa.Bloqueada && e.CodigoFalha == EtapaFluxoEntity.CodigoResultadoBloqueado
                orderby e.Id
                select new { Etapa = e, FluxoPublicId = f.PublicId, EntregaPublicId = en.PublicId })
                .ToListAsync(cancellationToken);

            return achadas
                .Select(a => (a, Ambiente: AmbienteDaEtapa(a.Etapa.Etapa)))
                .Where(x => x.Ambiente is not null && ambientes.Contains(x.Ambiente.Value))
                .Select(x => new EtapaParaReavaliar(x.a.Etapa, x.a.Etapa.FluxoId, x.a.FluxoPublicId, x.a.EntregaPublicId, x.Ambiente!.Value))
                .ToList();
        }

        public async Task<UltimoDeploy?> ObterUltimoDeployAsync(long fluxoId, AmbienteDeploy ambiente, CancellationToken cancellationToken = default)
        {
            var deploys = contexto.Set<AnaliseEntity>().Where(a => a.FluxoId == fluxoId && a.Ambiente == ambiente && a.Escopo == EscopoAnalise.Deploy);
            var ultima = await deploys.MaxAsync(a => (long?)a.PipelineGitLabId, cancellationToken);
            if (ultima is null)
                return null;

            var analises = await deploys.AsNoTracking().Include(a => a.Achados).AsSplitQuery()
                .Where(a => a.PipelineGitLabId == ultima).OrderBy(a => a.Id).ToListAsync(cancellationToken);
            var decisao = await contexto.Set<DecisaoDoGateEntity>().AsNoTracking()
                .Where(d => d.FluxoId == fluxoId && d.Ambiente == ambiente && d.Momento == MomentoDoGate.Resultado && d.PipelineGitLabId == ultima)
                .FirstOrDefaultAsync(cancellationToken);
            return new UltimoDeploy(ultima.Value, analises, decisao is null ? null
                : new AvaliacaoDoGate(decisao.Decisao, new ContagemDeSeveridade(decisao.Critica, decisao.Alta, decisao.Media, decisao.Baixa), decisao.Motivo));
        }

        public async Task<IReadOnlyList<AnaliseEntity>> ListarAnalisesDoBloqueioAsync(
            long fluxoId, AmbienteDeploy ambiente, CancellationToken cancellationToken = default)
        {
            var analises = contexto.Set<AnaliseEntity>().Where(a => a.FluxoId == fluxoId && a.Ambiente == ambiente);
            var doArtefato = await analises.Where(a => a.Escopo == EscopoAnalise.Artefato)
                .MaxAsync(a => (long?)a.PipelineGitLabId, cancellationToken);
            var doDeploy = await analises.Where(a => a.Escopo == EscopoAnalise.Deploy)
                .MaxAsync(a => (long?)a.PipelineGitLabId, cancellationToken);
            // Deploy anterior ao último Artefato analisado é de uma tentativa passada (a mesma regra da tela de análises).
            var (escopo, pipeline) = doDeploy is null || doDeploy < doArtefato
                ? (EscopoAnalise.Artefato, doArtefato)
                : (EscopoAnalise.Deploy, doDeploy);

            return await analises.AsNoTracking().Include(a => a.Achados).AsSplitQuery()
                .Where(a => a.Escopo == escopo && a.PipelineGitLabId == pipeline).OrderBy(a => a.Id).ToListAsync(cancellationToken);
        }

        private static AmbienteDeploy? AmbienteDaEtapa(EtapaDoFluxo etapa) => etapa switch
        {
            EtapaDoFluxo.Qa => AmbienteDeploy.Qa,
            EtapaDoFluxo.Hml => AmbienteDeploy.Hml,
            EtapaDoFluxo.Prd => AmbienteDeploy.Producao,
            _ => null
        };
    }
}
