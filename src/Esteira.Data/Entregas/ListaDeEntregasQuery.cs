using Esteira.Application.Common.Paginacao;
using Esteira.Application.Entregas.Queries.Listar;
using Esteira.Application.Entregas.Queries.Obter;
using Esteira.Data.Common.Persistence;
using Esteira.Data.Common.Persistence.Extensions;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using Microsoft.EntityFrameworkCore;

namespace Esteira.Data.Entregas
{
    // E1c: lista de Entregas (EsteiraReadContext, sem tracking). Número de consultas fixo, qualquer que seja o tamanho da página.
    public sealed class ListaDeEntregasQuery(EsteiraReadContext contexto) : IListaDeEntregasQuery
    {
        // Projeção plana (member-init, para o `sort` do PaginarAsync).
        public sealed class Linha
        {
            public long Id { get; init; }
            public DateTime AbertaEm { get; init; }
        }

        private static readonly OrdenacaoPadrao<Linha> Padrao = OrdenacaoPadrao<Linha>.Por(l => l.AbertaEm, true).Depois(l => l.Id, true);

        public async Task<Result<PaginaDto<EntregaDaLista>>> ListarAsync(
            PaginacaoDto paginacao, string sub, bool ehMor, CancellationToken cancellationToken = default)
        {
            // Só as Entregas das Aplicações em que a pessoa tem algum papel (MOR: todas). O filtro é no banco, antes da contagem.
            var papeis = contexto.Set<PapelAplicacaoEntity>();
            var escopo = contexto.Set<EntregaEntity>().Where(e => ehMor || papeis.Any(p => p.AplicacaoId == e.AplicacaoId && p.Usuario == sub));

            var pagina = await escopo.PaginarAsync(paginacao, e => new Linha { Id = e.Id, AbertaEm = e.AbertaEm }, Padrao, cancellationToken);
            if (!pagina.IsSuccess)
                return Result<PaginaDto<EntregaDaLista>>.Falha([.. pagina.Errors]);

            return Result<PaginaDto<EntregaDaLista>>.Sucesso(new PaginaDto<EntregaDaLista>
            {
                Itens = await CarregarAsync(pagina.Value.Itens.Select(l => l.Id).ToList(), cancellationToken),
                Pagina = pagina.Value.Pagina,
                TamanhoPagina = pagina.Value.TamanhoPagina,
                Total = pagina.Value.Total
            });
        }

        // As Entregas da página, na ordem dela, lidas em lote.
        private async Task<IReadOnlyList<EntregaDaLista>> CarregarAsync(List<long> ids, CancellationToken ct)
        {
            if (ids.Count == 0)
                return [];

            var entregas = await contexto.Set<EntregaEntity>()
                .Include(e => e.Fluxos).ThenInclude(f => f.Fatias)
                .Include(e => e.Fluxos).ThenInclude(f => f.Etapas)
                .AsSplitQuery()
                .Where(e => ids.Contains(e.Id))
                .ToDictionaryAsync(e => e.Id, ct);

            var aplicacaoIds = entregas.Values.Select(e => e.AplicacaoId).Distinct().ToList();
            var aplicacoes = await contexto.Set<AplicacaoEntity>().Where(a => aplicacaoIds.Contains(a.Id))
                .Select(a => new { a.Id, a.PublicId, a.Nome })
                .ToDictionaryAsync(a => a.Id, ct);

            var projetoIds = entregas.Values.SelectMany(e => e.Fluxos).Select(f => f.ProjetoId).Distinct().ToList();
            var projetos = await contexto.Set<ProjetoEntity>().Where(p => projetoIds.Contains(p.Id))
                .Select(p => new ProjetoDoFluxo(p.Id, p.PublicId, p.Nome, p.Caminho, p.DaPropriaEsteira))
                .ToListAsync(ct);

            return ids.Select(id =>
            {
                var entrega = entregas[id];
                var aplicacao = aplicacoes[entrega.AplicacaoId];
                var dela = entrega.Fluxos.Select(f => f.ProjetoId).ToHashSet();
                return new EntregaDaLista(entrega, aplicacao.PublicId, aplicacao.Nome, projetos.Where(p => dela.Contains(p.Id)).ToList());
            }).ToList();
        }
    }
}
