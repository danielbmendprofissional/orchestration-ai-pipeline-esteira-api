using Esteira.Application.Interfaces.Fatias;
using Esteira.Data.Common.Persistence;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;
using Microsoft.EntityFrameworkCore;

namespace Esteira.Data.Fatias
{
    // E7b: todas as `LiberacaoDaFatia` das Aplicações pedidas numa consulta só (sem N+1). Só leitura; o instantâneo do GitLab não passa por aqui.
    public sealed class LiberacoesDoPainelQuery(EsteiraReadContext contexto) : ILiberacoesDoPainelQuery
    {
        public async Task<IReadOnlyDictionary<Guid, IReadOnlyList<LiberacaoNoPainel>>> ListarAsync(
            IReadOnlyList<Guid> aplicacoes, CancellationToken cancellationToken = default)
        {
            if (aplicacoes.Count == 0)
                return new Dictionary<Guid, IReadOnlyList<LiberacaoNoPainel>>();

            var linhas = await (
                from l in contexto.Set<LiberacaoDaFatiaEntity>()
                join app in contexto.Set<AplicacaoEntity>() on l.AplicacaoId equals app.Id
                join e in contexto.Set<EntregaEntity>() on l.EntregaId equals e.Id
                where aplicacoes.Contains(app.PublicId)
                orderby l.CodigoFatia
                select new
                {
                    App = app.PublicId, l.CodigoFatia, l.Estado, l.SemFlag, l.CriadaEm, l.LiberadaDepois,
                    l.DecididaPorNome, l.ExcluidaPorNome, l.MotivoExclusao, l.ExcluidaEm, l.IssueDeLimpezaNumero, Entrega = e.PublicId,
                    Decidida = e.LiberacaoDecididaEm != null,
                }).ToListAsync(cancellationToken);

            var pipelines = await PipelinesAsync(
                linhas.Where(l => l.Estado is EstadoLiberacao.Liberando or EstadoLiberacao.FalhaAoLiberar)
                    .Select(l => (l.Entrega, l.CodigoFatia)).ToList(),
                cancellationToken);

            return linhas.GroupBy(l => l.App).ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<LiberacaoNoPainel>)g.Select(l =>
                {
                    var pipeline = pipelines.GetValueOrDefault((l.Entrega, l.CodigoFatia));
                    return new LiberacaoNoPainel(
                        l.CodigoFatia, l.Estado, l.SemFlag, l.CriadaEm, l.LiberadaDepois, l.DecididaPorNome, l.ExcluidaPorNome, l.MotivoExclusao,
                        l.Entrega, l.Decidida, l.ExcluidaEm, l.IssueDeLimpezaNumero, pipeline.Caminho, pipeline.PipelineId);
                }).ToList());
        }

        // Uma consulta só para as Fatias em andamento: vale a ação mais nova de ligar flag da Entrega de origem que leva a Fatia.
        private async Task<Dictionary<(Guid, string), (string? Caminho, long? PipelineId)>> PipelinesAsync(
            IReadOnlyList<(Guid Entrega, string Codigo)> fatias, CancellationToken cancellationToken)
        {
            if (fatias.Count == 0)
                return [];

            var entregas = fatias.Select(f => f.Entrega).Distinct().ToList();
            var codigos = fatias.Select(f => f.Codigo).Distinct().ToList();
            var acoes = await (
                from a in contexto.Set<AcaoBotEntity>()
                join f in contexto.Set<FluxoEntity>() on a.FluxoId equals f.Id
                join e in contexto.Set<EntregaEntity>() on f.EntregaId equals e.Id
                join p in contexto.Set<ProjetoEntity>() on f.ProjetoId equals p.Id
                from x in f.Fatias
                where (a.Tipo == TipoAcaoBot.Liberar || a.Tipo == TipoAcaoBot.AplicarFlags)
                    && entregas.Contains(e.PublicId) && codigos.Contains(x.CodigoFatia)
                orderby a.Id
                select new { Entrega = e.PublicId, x.CodigoFatia, p.Caminho, a.PipelineId }).ToListAsync(cancellationToken);

            return acoes.GroupBy(a => (a.Entrega, a.CodigoFatia)).ToDictionary(g => g.Key, g => ((string?)g.Last().Caminho, g.Last().PipelineId));
        }

        // E8: as `FatiaExcluida` das Aplicações pedidas numa consulta só (sem N+1).
        public async Task<IReadOnlyDictionary<Guid, IReadOnlyList<ExclusaoNoPainel>>> ListarExclusoesAsync(
            IReadOnlyList<Guid> aplicacoes, CancellationToken cancellationToken = default)
        {
            if (aplicacoes.Count == 0)
                return new Dictionary<Guid, IReadOnlyList<ExclusaoNoPainel>>();

            var linhas = await (
                from x in contexto.Set<FatiaExcluidaEntity>()
                join app in contexto.Set<AplicacaoEntity>() on x.AplicacaoId equals app.Id
                where aplicacoes.Contains(app.PublicId)
                orderby x.CodigoFatia
                select new { App = app.PublicId, x.CodigoFatia, x.SemFlag, x.IssueDeLimpezaNumero, x.ExcluidaEm, x.ExcluidaPorNome, x.MotivoExclusao })
                .ToListAsync(cancellationToken);

            return linhas.GroupBy(l => l.App).ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<ExclusaoNoPainel>)g.Select(l => new ExclusaoNoPainel(
                    l.CodigoFatia, l.SemFlag, l.IssueDeLimpezaNumero, l.ExcluidaEm, l.ExcluidaPorNome, l.MotivoExclusao)).ToList());
        }
    }
}
