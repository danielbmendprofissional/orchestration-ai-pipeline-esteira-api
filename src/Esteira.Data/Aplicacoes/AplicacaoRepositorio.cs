using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Data.Common.Persistence;
using Esteira.Domain.Aplicacoes;
using Microsoft.EntityFrameworkCore;

namespace Esteira.Data.Aplicacoes
{
    public sealed class AplicacaoRepositorio(EsteiraContext contexto) : IAplicacaoRepositorio
    {
        public Task<AplicacaoEntity?> ObterAsync(long id, CancellationToken cancellationToken = default)
            => contexto.Set<AplicacaoEntity>().FirstOrDefaultAsync(a => a.Id == id, cancellationToken);

        public Task<bool> SiglaExisteAsync(string sigla, long? exceto, CancellationToken cancellationToken = default)
            => contexto.Set<AplicacaoEntity>().AnyAsync(a => a.Sigla == sigla && (exceto == null || a.Id != exceto), cancellationToken);

        public Task<bool> GrupoVinculadoAsync(long grupoGitLabId, CancellationToken cancellationToken = default)
            => contexto.Set<AplicacaoEntity>().AnyAsync(a => a.GrupoGitLabId == grupoGitLabId, cancellationToken);

        // Perdeu a corrida de gravação: o estado pendente (Aplicação alterada e auditoria) é do perdedor e não vale mais.
        public async Task<decimal?> ObterTetoCustoGravadoAsync(long id, CancellationToken cancellationToken = default)
        {
            contexto.ChangeTracker.Clear();
            return await contexto.Set<AplicacaoEntity>().AsNoTracking()
                .Where(a => a.Id == id).Select(a => a.TetoCustoAgentesUsd).SingleAsync(cancellationToken);
        }

        public async Task<int> ObterPrazoLimpezaGravadoAsync(long id, CancellationToken cancellationToken = default)
        {
            contexto.ChangeTracker.Clear();
            return await contexto.Set<AplicacaoEntity>().AsNoTracking()
                .Where(a => a.Id == id).Select(a => a.PrazoLimpezaDias).SingleAsync(cancellationToken);
        }

        public async Task AdicionarAsync(AplicacaoEntity aplicacao, CancellationToken cancellationToken = default)
            => await contexto.Set<AplicacaoEntity>().AddAsync(aplicacao, cancellationToken);

        public async Task AdicionarPoliticaAsync(PoliticaSeveridadeEntity politica, CancellationToken cancellationToken = default)
            => await contexto.Set<PoliticaSeveridadeEntity>().AddAsync(politica, cancellationToken);

        public Task<PoliticaSeveridadeEntity?> ObterPoliticaAsync(long aplicacaoId, AmbientePolitica ambiente, CancellationToken cancellationToken = default)
            => contexto.Set<PoliticaSeveridadeEntity>().FirstOrDefaultAsync(p => p.AplicacaoId == aplicacaoId && p.Ambiente == ambiente, cancellationToken);
    }
}
