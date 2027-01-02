using Esteira.Application.Entregas.Queries.Abertura;
using Esteira.Application.Fatias;
using Esteira.Data.Common.Persistence;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
using Microsoft.EntityFrameworkCore;

namespace Esteira.Data.Entregas
{
    // E1a.2: Projetos ativos da Aplicação com as dependências do cadastro (A1) e as versões já atribuídas aos Fluxos (a maior é a em produção).
    // Stack Dotnet = api, Angular = frontend (a mesma tradução do Painel); `Outro` volta com Repositorio nulo.
    public sealed class AberturaQuery(EsteiraReadContext contexto) : IAberturaQuery
    {
        public async Task<IReadOnlyList<ProjetoDaAbertura>> ListarProjetosAsync(Guid aplicacaoPublicId, CancellationToken cancellationToken = default)
        {
            var projetos = await (
                from p in contexto.Set<ProjetoEntity>()
                join a in contexto.Set<AplicacaoEntity>() on p.AplicacaoId equals a.Id
                where a.PublicId == aplicacaoPublicId && p.Ativo
                orderby p.Id
                select new { p.Id, p.PublicId, p.Nome, p.Stack, p.ProjetoGitLabId, Grupo = a.GrupoGitLabCaminho })
                .ToListAsync(cancellationToken);

            var ids = projetos.Select(p => p.Id).ToList();
            var publicos = projetos.ToDictionary(p => p.Id, p => p.PublicId);

            var entidades = await contexto.Set<ProjetoEntity>().Where(p => ids.Contains(p.Id)).ToListAsync(cancellationToken);
            var cadastradas = (await contexto.Set<DependenciaProjetoEntity>()
                    .Where(d => ids.Contains(d.ProjetoId)).Select(d => new { d.ProjetoId, d.DependeDeProjetoId }).ToListAsync(cancellationToken))
                .Select(d => (d.ProjetoId, d.DependeDeProjetoId));
            var dependencias = OrdemDosProjetos.Arestas(entidades, cadastradas).ToLookup(d => d.ProjetoId, d => d.DependeDeProjetoId);

            var versoes = (await contexto.Set<FluxoEntity>()
                    .Where(f => ids.Contains(f.ProjetoId) && f.Versao != null).Select(f => new { f.ProjetoId, Versao = f.Versao!, f.Sha, f.RevertidoEm }).ToListAsync(cancellationToken))
                .ToLookup(f => f.ProjetoId);

            var semHml = (await contexto.Set<AmbienteProjetoEntity>()
                    .Where(a => ids.Contains(a.ProjetoId) && a.Ambiente == AmbienteDeploy.Hml && !a.Habilitado)
                    .Select(a => a.ProjetoId).ToListAsync(cancellationToken))
                .ToHashSet();

            return projetos.Select(p => new ProjetoDaAbertura(
                p.PublicId, p.Nome,
                p.Stack switch { Stack.Dotnet => RepositorioFatia.Api, Stack.Angular => RepositorioFatia.Frontend, _ => null },
                dependencias[p.Id].Where(publicos.ContainsKey).Select(d => publicos[d]).ToList(),
                versoes[p.Id].Select(v => v.Versao).ToList(), semHml.Contains(p.Id),
                // Fluxo revertido não está em produção: o SHA e a versão no ar são os do maior que não voltou.
                versoes[p.Id].Where(v => v.RevertidoEm == null && v.Sha is not null && VersaoPublicada.Criar(v.Versao).IsSuccess)
                    .OrderByDescending(v => VersaoPublicada.Criar(v.Versao).Value).FirstOrDefault()?.Sha,
                p.ProjetoGitLabId, p.Grupo,
                versoes[p.Id].Any(v => v.RevertidoEm != null)
                    ? versoes[p.Id].Where(v => v.RevertidoEm == null && VersaoPublicada.Criar(v.Versao).IsSuccess)
                        .Select(v => VersaoPublicada.Criar(v.Versao).Value).Max()?.ToString()
                    : null)).ToList();
        }

        public async Task<IReadOnlyList<Guid>> ListarProjetosEmRollbackAsync(Guid aplicacaoPublicId, CancellationToken cancellationToken = default)
            => await (
                from r in contexto.Set<RollbackDoProjetoEntity>()
                join p in contexto.Set<ProjetoEntity>() on r.ProjetoId equals p.Id
                join a in contexto.Set<AplicacaoEntity>() on p.AplicacaoId equals a.Id
                where a.PublicId == aplicacaoPublicId && r.EncerradoEm == null && r.Estado != EstadoDoRollback.Concluido
                select p.PublicId).Distinct().ToListAsync(cancellationToken);

        public async Task<IReadOnlyList<RollbackNoAr>> ListarRollbacksNoArAsync(Guid aplicacaoPublicId, CancellationToken cancellationToken = default)
        {
            var linhas = await (
                from r in contexto.Set<RollbackDoProjetoEntity>()
                join p in contexto.Set<ProjetoEntity>() on r.ProjetoId equals p.Id
                join a in contexto.Set<AplicacaoEntity>() on p.AplicacaoId equals a.Id
                where a.PublicId == aplicacaoPublicId
                select new { Projeto = p.PublicId, Rollback = r }).ToListAsync(cancellationToken);

            var noAr = linhas.GroupBy(x => x.Projeto).Select(g => g.OrderByDescending(x => x.Rollback.Id).First())
                .Where(x => x.Rollback.Aberto && x.Rollback.Estado == EstadoDoRollback.Concluido).ToList();
            if (noAr.Count == 0)
                return [];

            var ids = noAr.SelectMany(x => new[] { x.Rollback.FluxoRevertidoId, x.Rollback.FluxoAlvoId }).Distinct().ToList();
            var fluxos = await contexto.Set<FluxoEntity>().Include(f => f.Fatias).Where(f => ids.Contains(f.Id))
                .ToDictionaryAsync(f => f.Id, cancellationToken);

            return noAr.Select(x => new RollbackNoAr(
                x.Projeto, x.Rollback.ConcluidoEm ?? x.Rollback.PedidoEm, x.Rollback.PedidoPorNome, x.Rollback.Motivo,
                fluxos.GetValueOrDefault(x.Rollback.FluxoRevertidoId)?.Fatias.Select(f => f.CodigoFatia).Order(StringComparer.Ordinal).ToList() ?? [],
                fluxos.GetValueOrDefault(x.Rollback.FluxoRevertidoId)?.Versao,
                fluxos.GetValueOrDefault(x.Rollback.FluxoAlvoId)?.Versao)).ToList();
        }

        public async Task<IReadOnlyList<FatiaExcluidaEntity>> ListarFatiasExcluidasAsync(Guid aplicacaoPublicId, CancellationToken cancellationToken = default)
            => await (
                from x in contexto.Set<FatiaExcluidaEntity>()
                join a in contexto.Set<AplicacaoEntity>() on x.AplicacaoId equals a.Id
                where a.PublicId == aplicacaoPublicId
                orderby x.CodigoFatia
                select x).ToListAsync(cancellationToken);

        public async Task<IReadOnlyList<string>> ListarFatiasALimparAsync(Guid aplicacaoPublicId, CancellationToken cancellationToken = default)
            => await (
                from c in contexto.Set<CancelamentoDeFatiaEntity>()
                join a in contexto.Set<AplicacaoEntity>() on c.AplicacaoId equals a.Id
                where a.PublicId == aplicacaoPublicId && c.Destino == DestinoDoCodigo.Reverter
                select c.CodigoFatia).Distinct().ToListAsync(cancellationToken);
    }
}
