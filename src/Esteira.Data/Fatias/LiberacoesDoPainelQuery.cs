using Esteira.Application.Interfaces.Fatias;
using Esteira.Data.Common.Persistence;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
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

            return linhas.GroupBy(l => l.App).ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<LiberacaoNoPainel>)g.Select(l => new LiberacaoNoPainel(
                    l.CodigoFatia, l.Estado, l.SemFlag, l.CriadaEm, l.LiberadaDepois, l.DecididaPorNome, l.ExcluidaPorNome, l.MotivoExclusao, l.Entrega, l.Decidida, l.ExcluidaEm, l.IssueDeLimpezaNumero)).ToList());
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
