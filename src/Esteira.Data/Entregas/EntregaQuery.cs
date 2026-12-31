using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Queries.Obter;
using Esteira.Data.Common.Persistence;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;
using Microsoft.EntityFrameworkCore;

namespace Esteira.Data.Entregas
{
    // Leitura da Entrega (EsteiraReadContext, sem tracking) com Fluxos, Fatias e Etapas.
    public sealed class EntregaQuery(EsteiraReadContext contexto, IOpcoesDaOrquestracao? opcoes = null, IUrlDaDocumentacao? url = null) : IEntregaQuery
    {
        public async Task<EntregaParaLeitura?> ObterAsync(Guid entregaPublicId, CancellationToken cancellationToken = default)
        {
            var entrega = await contexto.Set<EntregaEntity>()
                .Include(e => e.Fluxos).ThenInclude(f => f.Fatias)
                .Include(e => e.Fluxos).ThenInclude(f => f.Etapas)
                .AsSplitQuery()
                .FirstOrDefaultAsync(e => e.PublicId == entregaPublicId, cancellationToken);
            if (entrega is null)
                return null;

            var aplicacao = await contexto.Set<AplicacaoEntity>()
                .Where(a => a.Id == entrega.AplicacaoId)
                .Select(a => new { a.PublicId, a.Nome })
                .FirstAsync(cancellationToken);
            var pessoa = await contexto.Set<PessoaEntity>()
                .Where(p => p.Id == entrega.AbertaPorPessoaId)
                .Select(p => p.Nome)
                .FirstOrDefaultAsync(cancellationToken);

            var ids = entrega.Fluxos.Select(f => f.ProjetoId).ToList();
            var projetos = await contexto.Set<ProjetoEntity>()
                .Where(p => ids.Contains(p.Id))
                .Select(p => new ProjetoDoFluxo(p.Id, p.PublicId, p.Nome, p.Caminho, p.DaPropriaEsteira,
                    contexto.Set<AmbienteProjetoEntity>().Any(a => a.ProjetoId == p.Id && a.Ambiente == AmbienteDeploy.Hml && !a.Habilitado)))
                .ToListAsync(cancellationToken);

            var orquestracao = await LerOrquestracaoAsync(entrega, ids, cancellationToken);

            var liberacao = await LerLiberacaoAsync(entrega, ids, cancellationToken);

            // E6.5: os rollbacks (qualquer estado) dos Projetos dos Fluxos; a leitura decide o que é "em rollback" e o que só mostra.
            var rollbacks = await contexto.Set<RollbackDoProjetoEntity>().Where(r => ids.Contains(r.ProjetoId)).OrderBy(r => r.Id).ToListAsync(cancellationToken);

            // E6 review: só com Features:E4 e Features:E6 ligadas (como a leitura decide `e6`) e só o que o cálculo usa. Sem opções, carrega.
            IReadOnlyList<FluxoEntity>? fluxosDosProjetos = null;
            IReadOnlyList<(long ProjetoId, long DependeDeProjetoId)>? dependencias = null;
            if (opcoes is null || (opcoes.E4Ligada && opcoes.E6Ligada))
                fluxosDosProjetos = await LerFluxosDosProjetosAsync(entrega, ids, cancellationToken);

            var daAplicacao = await contexto.Set<ProjetoEntity>().Where(p => p.AplicacaoId == entrega.AplicacaoId).ToListAsync(cancellationToken);
            var cadastradas = (await contexto.Set<DependenciaProjetoEntity>()
                    .Where(d => contexto.Set<ProjetoEntity>().Any(p => p.AplicacaoId == entrega.AplicacaoId && p.Id == d.ProjetoId))
                    .Select(d => new { d.ProjetoId, d.DependeDeProjetoId }).ToListAsync(cancellationToken))
                .Select(d => (d.ProjetoId, d.DependeDeProjetoId));
            dependencias = OrdemDosProjetos.Arestas(daAplicacao, cadastradas);

            // E3c.6: quem pediu o hotfix (só na Entrega de hotfix).
            var quemPediu = entrega.PedidoDeHotfixId is { } pedidoId
                ? await contexto.Set<PedidoDeHotfixEntity>().Where(p => p.Id == pedidoId).Select(p => new { p.PedidoPorPessoaId, p.IssueNumero, p.Motivo }).FirstOrDefaultAsync(cancellationToken)
                : null;

            var cadastro = await contexto.Set<ProjetoEntity>().Where(p => ids.Contains(p.Id)).ToDictionaryAsync(p => p.Id, cancellationToken);
            var documentacoes = (await contexto.Set<DocumentacaoEntity>().Where(d => ids.Contains(d.ProjetoId)).ToListAsync(cancellationToken))
                .Select(d => new DocumentacaoDaLeitura(d.ProjetoId, d.Ambiente, Documentacao.Dto(url, cadastro[d.ProjetoId], d).Url, cadastro[d.ProjetoId].Stack == Stack.Dotnet))
                .ToList();

            return new EntregaParaLeitura(entrega, aplicacao.PublicId, aplicacao.Nome, pessoa ?? string.Empty, projetos, orquestracao, liberacao, rollbacks, fluxosDosProjetos, dependencias, quemPediu?.PedidoPorPessoaId, quemPediu?.IssueNumero, quemPediu?.Motivo, documentacoes);
        }

        // Para cada Fluxo da Entrega: o publicado vivo e não revertido mais recente depois dele (recusa "só o mais recente"), o alvo (o publicado
        // vivo, não revertido e com SHA logo antes) e os publicados entre o alvo e ele (`contract`). "Depois"/"antes" é a ordem de publicação (fim da prd;
        // empate pelo Id), como em RegrasDoRollback. Os da Entrega já vêm carregados; só os outros são lidos.
        private async Task<IReadOnlyList<FluxoEntity>> LerFluxosDosProjetosAsync(EntregaEntity entrega, List<long> projetoIds, CancellationToken ct)
        {
            var publicados = (await contexto.Set<FluxoEntity>()
                .Where(f => projetoIds.Contains(f.ProjetoId) && f.Etapas.Any(e => e.Etapa == EtapaDoFluxo.Prd && e.Estado == EstadoEtapa.Concluido))
                .Select(f => new
                {
                    f.Id,
                    f.ProjetoId,
                    Operavel = f.SuperadoEm == null && f.CanceladoEm == null && f.RevertidoEm == null,
                    TemSha = f.Sha != null,
                    PublicadoEm = f.Etapas.Where(e => e.Etapa == EtapaDoFluxo.Prd).Select(e => e.UltimoEventoEm).FirstOrDefault()
                })
                .ToListAsync(ct))
                .Select(p => (p.Id, p.ProjetoId, p.Operavel, p.TemSha, Chave: (p.PublicadoEm, p.Id)))
                .ToList();

            var necessarios = new HashSet<long>();
            foreach (var f in entrega.Fluxos)
            {
                var chave = RegrasDoRollback.ChaveDePublicacao(f);
                var doProjeto = publicados.Where(p => p.ProjetoId == f.ProjetoId && p.Id != f.Id).ToList();
                var posterior = doProjeto.Where(p => p.Operavel && p.Chave.CompareTo(chave) > 0).OrderByDescending(p => p.Chave).FirstOrDefault();
                if (posterior.Id != 0)
                    necessarios.Add(posterior.Id);
                var alvo = doProjeto.Where(p => p.Operavel && p.TemSha && p.Chave.CompareTo(chave) < 0).OrderByDescending(p => p.Chave).FirstOrDefault();
                if (alvo.Id != 0)
                    foreach (var p in doProjeto.Where(p => p.Chave.CompareTo(alvo.Chave) >= 0 && p.Chave.CompareTo(chave) <= 0))
                        necessarios.Add(p.Id);
            }

            var delaEntrega = entrega.Fluxos.Select(f => f.Id).ToHashSet();
            var faltam = necessarios.Where(i => !delaEntrega.Contains(i)).ToList();
            var outros = await contexto.Set<FluxoEntity>()
                .Include(f => f.Fatias).Include(f => f.Etapas).AsSplitQuery()
                .Where(f => faltam.Contains(f.Id)).ToListAsync(ct);
            return [.. entrega.Fluxos.Concat(outros).OrderBy(f => f.Id)];
        }

        // E7.6: a Liberação da Entrega, os flags de produção dos Projetos dos Fluxos e as divergências abertas deles.
        private async Task<LiberacaoDaLeitura> LerLiberacaoAsync(EntregaEntity entrega, List<long> projetoIds, CancellationToken ct)
        {
            var fatias = await contexto.Set<LiberacaoDaFatiaEntity>().Where(l => l.EntregaId == entrega.Id).OrderBy(l => l.CodigoFatia).ToListAsync(ct);
            var flags = await contexto.Set<FlagDoAmbienteEntity>()
                .Where(f => projetoIds.Contains(f.ProjetoId) && f.Ambiente == AmbienteDeploy.Producao).OrderBy(f => f.CodigoFatia).ToListAsync(ct);
            var divergentes = (await contexto.Set<DivergenciaDeFlagEntity>()
                .Where(d => projetoIds.Contains(d.ProjetoId) && d.Ambiente == AmbienteDeploy.Producao && d.ResolvidaEm == null)
                .Select(d => new { d.ProjetoId, d.CodigoFatia }).ToListAsync(ct)).Select(d => (d.ProjetoId, d.CodigoFatia)).ToList();
            return new LiberacaoDaLeitura(fatias, flags, divergentes);
        }

        // E4.5: fila (com a posição FIFO por Projeto×Ambiente), ocupação, Deploys por Etapa e os PublicIds dos Fluxos citados.
        private async Task<OrquestracaoDaLeitura> LerOrquestracaoAsync(EntregaEntity entrega, List<long> projetoIds, CancellationToken ct)
        {
            var filas = await contexto.Set<FilaAmbienteEntity>().Where(f => projetoIds.Contains(f.ProjetoId)).ToListAsync(ct);
            var fila = filas
                .GroupBy(f => (f.ProjetoId, f.Ambiente))
                .SelectMany(g => g.OrderBy(f => f.EntrouEm).ThenBy(f => f.Id).Select((f, i) => new FilaDaLeitura(f.ProjetoId, f.Ambiente, f.FluxoId, i + 1)))
                .ToList();

            var ocupacoes = (await contexto.Set<OcupacaoAmbienteEntity>().Where(o => projetoIds.Contains(o.ProjetoId)).ToListAsync(ct))
                .Select(o => new OcupacaoDaLeitura(o.ProjetoId, o.Ambiente, o.FluxoId)).ToList();

            var etapaIds = entrega.Fluxos.SelectMany(f => f.Etapas).Select(e => e.Id).ToList();
            var deploys = (await contexto.Set<DeployEntity>().Where(d => etapaIds.Contains(d.EtapaFluxoId)).ToListAsync(ct))
                .Select(d => new DeployDaLeitura(d.EtapaFluxoId, d.Destino, d.Ordem, d.Estado)).ToList();

            var citados = ocupacoes.Select(o => o.FluxoId)
                .Concat(entrega.Fluxos.Where(f => f.SuperadoPorFluxoId is not null).Select(f => f.SuperadoPorFluxoId!.Value))
                .Distinct().ToList();
            var publicIds = await contexto.Set<FluxoEntity>().Where(f => citados.Contains(f.Id)).Select(f => new { f.Id, f.PublicId })
                .ToDictionaryAsync(f => f.Id, f => f.PublicId, ct);

            // E4.8: estado do qa de quem superou (pode ser de outra Entrega): decide até quando o flag do Superado segue ligado no qa.
            var superadores = entrega.Fluxos.Where(f => f.SuperadoPorFluxoId is not null).Select(f => f.SuperadoPorFluxoId!.Value).Distinct().ToList();
            var qaEtapas = await contexto.Set<EtapaFluxoEntity>()
                .Where(e => superadores.Contains(e.FluxoId) && e.Etapa == EtapaDoFluxo.Qa).Select(e => new { e.Id, e.FluxoId, e.Estado }).ToListAsync(ct);
            var qaIds = qaEtapas.Select(e => e.Id).ToList();
            var comDeploy = (await contexto.Set<DeployEntity>().Where(d => qaIds.Contains(d.EtapaFluxoId) && d.Estado == EstadoDeploy.Concluido)
                .Select(d => d.EtapaFluxoId).Distinct().ToListAsync(ct)).ToHashSet();
            var qaDosSuperadores = qaEtapas.ToDictionary(e => e.FluxoId, e => new QaDoSuperador(e.Estado, comDeploy.Contains(e.Id)));

            // E4b: todas as versões gravadas dos Projetos (a prevista usa a maior) e a Ação `rotular` mais recente de cada Fluxo da Entrega.
            var versoes = (await contexto.Set<FluxoEntity>().Where(x => projetoIds.Contains(x.ProjetoId) && x.Versao != null)
                .Select(x => new { x.ProjetoId, Versao = x.Versao! }).ToListAsync(ct))
                .GroupBy(x => x.ProjetoId).ToDictionary(g => g.Key, g => (IReadOnlyList<string>)g.Select(x => x.Versao).ToList());
            var fluxoIds = entrega.Fluxos.Select(x => x.Id).ToList();
            var tiposDeEscrita = EsperaDoGitLab.Tipos;
            var escritas = await contexto.Set<AcaoBotEntity>()
                .Where(a => a.FluxoId != null && fluxoIds.Contains(a.FluxoId.Value) && tiposDeEscrita.Contains(a.Tipo))
                .ToListAsync(ct);
            var rotulos = (await contexto.Set<AcaoBotEntity>().Where(a => a.Tipo == TipoAcaoBot.Rotular && a.FluxoId != null && fluxoIds.Contains(a.FluxoId.Value)).ToListAsync(ct))
                .GroupBy(a => a.FluxoId!.Value).ToDictionary(g => g.Key, g => g.OrderByDescending(a => a.Id).First());

            // X6 (critério 8): as Ações `reexecutar` dos Fluxos da Entrega (trava de segundo clique).
            var reexecucoes = await contexto.Set<AcaoBotEntity>()
                .Where(a => a.Tipo == TipoAcaoBot.Reexecutar && a.FluxoId != null && fluxoIds.Contains(a.FluxoId.Value)).ToListAsync(ct);

            var reversoes = await contexto.Set<AcaoBotEntity>()
                .Where(a => a.Tipo == TipoAcaoBot.Reverter && a.FluxoId != null && fluxoIds.Contains(a.FluxoId.Value)).ToListAsync(ct);

            var liberacoes = await contexto.Set<AcaoBotEntity>()
                .Where(a => (a.Tipo == TipoAcaoBot.Liberar || a.Tipo == TipoAcaoBot.AplicarFlags) && a.FluxoId != null && fluxoIds.Contains(a.FluxoId.Value)).ToListAsync(ct);

            var disparosFalhos = await contexto.Set<AcaoBotEntity>()
                .Where(a => (a.Tipo == TipoAcaoBot.DispararFluxo || a.Tipo == TipoAcaoBot.Promover || a.Tipo == TipoAcaoBot.Reexecutar)
                    && a.Estado == EstadoAcaoBot.Falhou && a.FluxoId != null && fluxoIds.Contains(a.FluxoId.Value)).ToListAsync(ct);

            return new OrquestracaoDaLeitura(fila, ocupacoes, deploys, publicIds, qaDosSuperadores, versoes, rotulos, reexecucoes, reversoes, disparosFalhos, liberacoes);
        }
    }
}
