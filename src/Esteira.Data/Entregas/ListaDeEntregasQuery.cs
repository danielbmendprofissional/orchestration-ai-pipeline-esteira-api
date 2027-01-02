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
            PaginacaoDto paginacao, FiltroDeEntregas filtro, string sub, bool ehMor, CancellationToken cancellationToken = default)
        {
            var consulta = DoGrupo(Escopo(filtro, sub, ehMor), filtro.Grupo);
            var pagina = await consulta.PaginarAsync(paginacao, e => new Linha { Id = e.Id, AbertaEm = e.AbertaEm }, Padrao, cancellationToken);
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

        public async Task<ContagensDeEntregaDto> ContarAsync(
            FiltroDeEntregas filtro, string sub, bool ehMor, CancellationToken cancellationToken = default)
        {
            var escopo = Escopo(filtro, sub, ehMor);
            Task<int> Contar(string grupo) => DoGrupo(escopo, grupo).CountAsync(cancellationToken);

            // Em sequência: o DbContext não aceita consultas simultâneas.
            return new ContagensDeEntregaDto(
                await Contar(GruposDeEntrega.Abertas),
                await Contar(GruposDeEntrega.Concluidas),
                await Contar(GruposDeEntrega.Canceladas),
                await Contar(GruposDeEntrega.Todas),
                await Contar(GruposDeEntrega.Rollback),
                await Contar(GruposDeEntrega.Hotfix));
        }

        // Só as Entregas das Aplicações em que a pessoa tem algum papel (MOR: todas). O filtro de Aplicação e a busca são
        // condições a mais sobre esse escopo (nunca o ampliam), aplicadas no banco, antes da contagem.
        private IQueryable<EntregaEntity> Escopo(FiltroDeEntregas filtro, string sub, bool ehMor) => Escopo(contexto, filtro, sub, ehMor);

        // Compartilhado com o painel (X2): o mesmo escopo por papel, uma só regra.
        internal static IQueryable<EntregaEntity> Escopo(EsteiraReadContext contexto, FiltroDeEntregas filtro, string sub, bool ehMor)
        {
            var papeis = contexto.Set<PapelAplicacaoEntity>();
            var aplicacoes = contexto.Set<AplicacaoEntity>();
            var consulta = contexto.Set<EntregaEntity>().Where(e => ehMor || papeis.Any(p => p.AplicacaoId == e.AplicacaoId && p.Usuario == sub));

            if (filtro.AplicacaoIds.Count > 0)
            {
                var pedidas = filtro.AplicacaoIds.ToList();
                consulta = consulta.Where(e => aplicacoes.Any(a => a.Id == e.AplicacaoId && pedidas.Contains(a.PublicId)));
            }

            if (!string.IsNullOrWhiteSpace(filtro.Busca))
            {
                // Curingas escapados: % _ \ são texto.
                var padrao = $"%{filtro.Busca.Trim().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_")}%";
                consulta = consulta.Where(e =>
                    (e.Nome != null && EF.Functions.ILike(e.Nome, padrao, "\\"))
                    || e.Fluxos.Any(f =>
                        (f.Versao != null && EF.Functions.ILike(f.Versao, padrao, "\\"))
                        || f.Fatias.Any(fatia => EF.Functions.ILike(fatia.CodigoFatia, padrao, "\\"))));
            }

            return consulta;
        }

        // Rollback ou flag rodando ou falho ainda pede ação: a encerrada volta para Abertas. Terminado, ela volta para Concluídas.
        private IQueryable<EntregaEntity> DoGrupo(IQueryable<EntregaEntity> consulta, string grupo)
        {
            var rollbacks = contexto.Set<RollbackDoProjetoEntity>();
            var comFlagPendente = ComFlagPendente(contexto);
            return grupo switch
            {
                GruposDeEntrega.Abertas => EmAndamento(contexto, consulta),
                GruposDeEntrega.Concluidas => consulta.Where(e => e.Situacao == SituacaoEntrega.Encerrada
                    && !(e.Fluxos.Any() && e.Fluxos.All(f => f.SuperadoEm != null))
                    && !comFlagPendente.Contains(e.Id)
                    && !e.Fluxos.Any(f => f.RevertidoEm != null && rollbacks.Any(r => r.ProjetoId == f.ProjetoId && r.EncerradoEm == null && r.Estado != EstadoDoRollback.Concluido))),
                GruposDeEntrega.Canceladas => consulta.Where(e => e.Situacao == SituacaoEntrega.Cancelada
                    || (e.Situacao == SituacaoEntrega.Encerrada && e.Fluxos.Any() && e.Fluxos.All(f => f.SuperadoEm != null))),
                GruposDeEntrega.Rollback => consulta.Where(e => e.Fluxos.Any(f => f.RevertidoEm != null)),
                GruposDeEntrega.Hotfix => consulta.Where(e => e.Tipo == TipoEntrega.Hotfix),
                _ => consulta
            };
        }

        // As Entregas com o flag de alguma Fatia sendo ligado ou desligado em produção, ou que falhou nisso.
        private static IQueryable<long> ComFlagPendente(EsteiraReadContext contexto)
        {
            var flags = contexto.Set<FlagDoAmbienteEntity>();
            var entregas = contexto.Set<EntregaEntity>();
            return contexto.Set<LiberacaoDaFatiaEntity>()
                .Where(l => l.Estado != EstadoLiberacao.Excluida
                    && (l.Estado == EstadoLiberacao.Liberando || l.Estado == EstadoLiberacao.FalhaAoLiberar
                        || flags.Any(f => f.CodigoFatia == l.CodigoFatia && (f.Estado == EstadoDoFlag.Aplicando || f.Estado == EstadoDoFlag.Falhou)
                            && entregas.Any(e => e.Id == l.EntregaId && e.Fluxos.Any(x => x.ProjetoId == f.ProjetoId)))))
                .Select(l => l.EntregaId);
        }

        // "Abertas" para a lista e o painel: a Entrega aberta e a encerrada com rollback ou flag ainda em andamento.
        internal static IQueryable<EntregaEntity> EmAndamento(EsteiraReadContext contexto, IQueryable<EntregaEntity> consulta)
        {
            var rollbacks = contexto.Set<RollbackDoProjetoEntity>();
            var comFlagPendente = ComFlagPendente(contexto);
            return consulta.Where(e => e.Situacao == SituacaoEntrega.Aberta
                || (e.Situacao == SituacaoEntrega.Encerrada
                    && (comFlagPendente.Contains(e.Id)
                        || e.Fluxos.Any(f => f.RevertidoEm != null && rollbacks.Any(r => r.ProjetoId == f.ProjetoId && r.EncerradoEm == null && r.Estado != EstadoDoRollback.Concluido)))));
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
                .Select(p => new ProjetoDoFluxo(p.Id, p.PublicId, p.Nome, p.Caminho, p.DaPropriaEsteira,
                    contexto.Set<AmbienteProjetoEntity>().Any(a => a.ProjetoId == p.Id && a.Ambiente == AmbienteDeploy.Hml && !a.Habilitado)))
                .ToListAsync(ct);

            // O que o estado de cada item usa, em lote para a página (mesmos dados que a leitura da Entrega).
            var fluxoIds = entregas.Values.SelectMany(e => e.Fluxos).Select(f => f.Id).ToList();
            var emFila = (await contexto.Set<FilaAmbienteEntity>().Where(f => fluxoIds.Contains(f.FluxoId)).Select(f => f.FluxoId).ToListAsync(ct))
                .ToHashSet();
            var rollbacks = await contexto.Set<RollbackDoProjetoEntity>().Where(r => projetoIds.Contains(r.ProjetoId)).ToListAsync(ct);
            var liberacoes = (await contexto.Set<LiberacaoDaFatiaEntity>().Where(l => ids.Contains(l.EntregaId)).ToListAsync(ct))
                .ToLookup(l => l.EntregaId);

            var flags = await contexto.Set<FlagDoAmbienteEntity>()
                .Where(f => projetoIds.Contains(f.ProjetoId) && f.Estado != EstadoDoFlag.Aplicado).ToListAsync(ct);

            return ids.Select(id =>
            {
                var entrega = entregas[id];
                var aplicacao = aplicacoes[entrega.AplicacaoId];
                var dela = entrega.Fluxos.Select(f => f.ProjetoId).ToHashSet();
                return new EntregaDaLista(entrega, aplicacao.PublicId, aplicacao.Nome, projetos.Where(p => dela.Contains(p.Id)).ToList(),
                    emFila, rollbacks.Where(r => dela.Contains(r.ProjetoId)).ToList(), liberacoes[id].ToList(),
                    flags.Where(f => dela.Contains(f.ProjetoId)).ToList());
            }).ToList();
        }
    }
}
