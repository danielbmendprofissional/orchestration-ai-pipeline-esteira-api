using Esteira.Application.Entregas.Hotfixes;
using Esteira.Data.Common.Persistence;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;
using Microsoft.EntityFrameworkCore;

namespace Esteira.Data.Entregas
{
    // E3c.3: os pedidos de hotfix das Aplicações dadas, numa consulta só (EsteiraReadContext).
    public sealed class PedidosDeHotfixQuery(EsteiraReadContext contexto) : IPedidosDeHotfixQuery
    {
        public async Task<IReadOnlyList<PedidoDaLista>> ListarAsync(IReadOnlyCollection<Guid> aplicacaoIds, CancellationToken cancellationToken = default)
        {
            if (aplicacaoIds.Count == 0)
                return [];

            var ids = aplicacaoIds.ToList();
            var entregas = contexto.Set<EntregaEntity>();
            var acoes = contexto.Set<AcaoBotEntity>();

            var linhas = await (
                from p in contexto.Set<PedidoDeHotfixEntity>()
                join a in contexto.Set<AplicacaoEntity>() on p.AplicacaoId equals a.Id
                join projeto in contexto.Set<ProjetoEntity>() on p.ProjetoId equals projeto.Id
                join pessoa in contexto.Set<PessoaEntity>() on p.PedidoPorPessoaId equals pessoa.Id
                where ids.Contains(a.PublicId)
                select new
                {
                    AplicacaoId = a.PublicId,
                    p.IssueNumero,
                    p.Motivo,
                    p.Executor,
                    pessoa.Sub,
                    PessoaNome = pessoa.Nome,
                    p.PedidoEm,
                    ProjetoPublicId = projeto.PublicId,
                    ProjetoNome = projeto.Nome,
                    projeto.Caminho,
                    projeto.ProjetoGitLabId,
                    projeto.Stack,
                    // Mesmo recorte do índice único: no máximo uma linha.
                    Entrega = entregas
                        .Where(e => e.PedidoDeHotfixId == p.Id && e.Situacao != SituacaoEntrega.Cancelada && e.SuperadaEm == null)
                        .Select(e => new { e.PublicId, e.Situacao })
                        .FirstOrDefault(),
                    // E3c.4: a trava por pedido deixa no máximo uma pedida ou executando.
                    Decisao = acoes
                        .Where(x => x.PedidoDeHotfixId == p.Id && (x.Estado == EstadoAcaoBot.Pedida || x.Estado == EstadoAcaoBot.Executando))
                        .Select(x => (TipoAcaoBot?)x.Tipo)
                        .FirstOrDefault()
                }).ToListAsync(cancellationToken);

            // Encerrada sem ser por Superada é a concluída.
            return linhas.Select(l => new PedidoDaLista(
                    l.AplicacaoId, l.IssueNumero, l.Motivo, l.Executor, l.Sub, l.PessoaNome, l.PedidoEm,
                    l.ProjetoPublicId, l.ProjetoNome, l.Caminho, l.ProjetoGitLabId, l.Stack,
                    l.Entrega?.PublicId, l.Entrega?.Situacao == SituacaoEntrega.Encerrada, l.Decisao))
                .ToList();
        }
    }
}
