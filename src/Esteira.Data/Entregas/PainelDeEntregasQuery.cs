using System.Linq.Expressions;
using Esteira.Application.Entregas.Queries.Listar;
using Esteira.Application.Entregas.Queries.Obter;
using Esteira.Application.Entregas.Queries.Painel;
using Esteira.Data.Common.Persistence;
using Esteira.Domain.Analises;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
using Microsoft.EntityFrameworkCore;

namespace Esteira.Data.Entregas
{
    // X2: leitura do painel (EsteiraReadContext, sem tracking), no mesmo escopo por papel da lista (E1c). Número de consultas
    // constante: cada indicador é uma agregação no banco, nunca um laço por Entrega.
    public sealed class PainelDeEntregasQuery(EsteiraReadContext contexto) : IPainelDeEntregasQuery
    {
        private static readonly EtapaDoPainel[] Etapas = Enum.GetValues<EtapaDoPainel>();

        public async Task<DadosDoPainel> LerAsync(
            IReadOnlyList<Guid> aplicacaoIds, IReadOnlyList<DateTime> semanas, string sub, bool ehMor, CancellationToken cancellationToken = default)
        {
            var filtro = new FiltroDeEntregas(GruposDeEntrega.Todas, aplicacaoIds, null);
            var escopo = ListaDeEntregasQuery.Escopo(contexto, filtro, sub, ehMor);
            var abertas = escopo.Where(e => e.Situacao == SituacaoEntrega.Aberta);

            var emAndamento = ListaDeEntregasQuery.EmAndamento(contexto, escopo);

            var total = await emAndamento.CountAsync(cancellationToken);
            var aplicacoes = await emAndamento.Select(e => e.AplicacaoId).Distinct().CountAsync(cancellationToken);

            var inicio = semanas[0];
            var fim = semanas[^1].AddDays(7);
            var marcos = MarcosDoPainel.Dos(escopo);

            var publicacoes = await PublicacoesAsync(marcos, semanas, inicio, fim, cancellationToken);
            var gate = await GateAsync(marcos, semanas, inicio, fim, cancellationToken);
            var ateProducao = await MediaAsync(marcos, DefinicoesDoPainel.ConclusaoDa(EtapaDoPainel.Prd), DefinicoesDoPainel.HorasAteProducao, inicio, fim, cancellationToken);

            var porEtapa = new Dictionary<EtapaDoPainel, TempoMedioDoPainel>();
            foreach (var etapa in Etapas)
                porEtapa[etapa] = await MediaAsync(marcos, DefinicoesDoPainel.ConclusaoDa(etapa), DefinicoesDoPainel.HorasDa(etapa), inicio, fim, cancellationToken);

            var bloqueadas = await BloqueadasAsync(abertas, cancellationToken);
            var ambientes = await AmbientesAsync(aplicacaoIds, sub, ehMor, cancellationToken);

            return new DadosDoPainel(total, aplicacoes, publicacoes, gate, ateProducao, porEtapa, bloqueadas.Total, bloqueadas.Entregas, ambientes);
        }

        private sealed class Problema
        {
            public long EntregaId { get; init; }
            public long Id { get; init; }
            public EstadoEtapa Estado { get; init; }
            public string? CodigoFalha { get; init; }
            public DateTime AtualizadaEm { get; init; }
        }

        // Entrega aberta com alguma Etapa Bloqueada ou Falhou num Fluxo não superado. Total completo; até 3 nomes, a mais recente primeiro;
        // `motivo` = o código da falha da Etapa que parou por último.
        private async Task<(int Total, IReadOnlyList<EntregaBloqueadaDto> Entregas)> BloqueadasAsync(IQueryable<EntregaEntity> abertas, CancellationToken ct)
        {
            IQueryable<Problema> problemas =
                from x in contexto.Set<EtapaFluxoEntity>().Where(DefinicoesDoPainel.EtapaComProblema)
                join f in contexto.Set<FluxoEntity>() on x.FluxoId equals f.Id
                where f.SuperadoEm == null && f.CanceladoEm == null
                select new Problema { EntregaId = f.EntregaId, Id = x.Id, Estado = x.Estado, CodigoFalha = x.CodigoFalha, AtualizadaEm = x.AtualizadaEm };

            var comProblema = abertas.Where(e => problemas.Any(p => p.EntregaId == e.Id));
            var total = await comProblema.CountAsync(ct);
            if (total == 0)
                return (0, []);

            var linhas = await comProblema
                .OrderByDescending(e => e.AbertaEm).ThenByDescending(e => e.Id)
                .Take(3)
                .Select(e => new
                {
                    e.PublicId,
                    e.Nome,
                    Ultima = problemas.Where(p => p.EntregaId == e.Id).OrderByDescending(p => p.AtualizadaEm).ThenByDescending(p => p.Id)
                        .Select(p => new { p.CodigoFalha, p.Estado }).FirstOrDefault()
                })
                .ToListAsync(ct);

            return (total, linhas.Select(l => new EntregaBloqueadaDto(l.PublicId, l.Nome,
                l.Ultima?.CodigoFalha ?? (l.Ultima?.Estado == EstadoEtapa.Falhou ? "falhou" : "bloqueada"))).ToList());
        }

        private sealed record LinhaDoProjeto(long Id, Guid PublicId, string Nome, Guid AplicacaoPublicId, string AplicacaoNome, string? Versao);

        private sealed record LinhaDaOcupacao(long ProjetoId, AmbienteDeploy Ambiente, Guid EntregaId, string? EntregaNome, EstadoEtapa Estado);

        private sealed record LinhaDoQa(long ProjetoId, long FluxoId, Guid EntregaId, string? EntregaNome, EstadoEtapa Estado);

        // A grade: Projetos das Aplicações no escopo (papel; MOR todas; filtro de Aplicação). Cinco consultas, qualquer que seja o volume.
        private async Task<IReadOnlyList<ProjetoDoPainelDto>> AmbientesAsync(
            IReadOnlyList<Guid> aplicacaoIds, string sub, bool ehMor, CancellationToken ct)
        {
            var papeis = contexto.Set<PapelAplicacaoEntity>();
            var aplicacoes = contexto.Set<AplicacaoEntity>().Where(a => ehMor || papeis.Any(p => p.AplicacaoId == a.Id && p.Usuario == sub));
            if (aplicacaoIds.Count > 0)
            {
                var pedidas = aplicacaoIds.ToList();
                aplicacoes = aplicacoes.Where(a => pedidas.Contains(a.PublicId));
            }

            // A versão publicada mais recente: Fluxo que vale (não superado, Entrega não cancelada) com a `prd` concluída.
            var vivos = contexto.Set<EntregaEntity>().Where(e => e.Situacao != SituacaoEntrega.Cancelada).SelectMany(e => e.Fluxos).Where(f => f.SuperadoEm == null && f.CanceladoEm == null);
            var projetos = await (
                from p in contexto.Set<ProjetoEntity>().Where(ProjetoEntity.ForaDaPropriaEsteira)
                join a in aplicacoes on p.AplicacaoId equals a.Id
                where a.Ativa && p.Ativo
                orderby a.Nome, p.Nome, p.Id
                select new LinhaDoProjeto(p.Id, p.PublicId, p.Nome, a.PublicId, a.Nome,
                    vivos.Where(f => f.ProjetoId == p.Id && f.Versao != null && f.Etapas.Any(x => x.Etapa == EtapaDoFluxo.Prd && x.Estado == EstadoEtapa.Concluido))
                        .OrderByDescending(f => f.Etapas.Where(x => x.Etapa == EtapaDoFluxo.Prd && x.Estado == EstadoEtapa.Concluido).Max(x => x.AtualizadaEm))
                        .ThenByDescending(f => f.Id)
                        .Select(f => f.Versao).FirstOrDefault()))
                .ToListAsync(ct);
            if (projetos.Count == 0)
                return [];

            var ids = projetos.Select(p => p.Id).ToList();

            var ocupacoes = await (
                from o in contexto.Set<OcupacaoAmbienteEntity>()
                where ids.Contains(o.ProjetoId)
                join f in contexto.Set<FluxoEntity>() on o.FluxoId equals f.Id
                join e in contexto.Set<EntregaEntity>() on f.EntregaId equals e.Id
                select new LinhaDaOcupacao(o.ProjetoId, o.Ambiente, e.PublicId, e.Nome,
                    f.Etapas.Where(x => x.Etapa == (o.Ambiente == AmbienteDeploy.Hml ? EtapaDoFluxo.Hml : EtapaDoFluxo.Prd)).Select(x => x.Estado).FirstOrDefault()))
                .ToListAsync(ct);

            var filas = await contexto.Set<FilaAmbienteEntity>().Where(f => ids.Contains(f.ProjetoId))
                .GroupBy(f => new { f.ProjetoId, f.Ambiente }).Select(g => new { g.Key.ProjetoId, g.Key.Ambiente }).ToListAsync(ct);

            // QA não tem ocupação: quem o ocupa é o Fluxo vivo, de Entrega aberta, com a Etapa qa em andamento, aguardando ou parada.
            var qa = (await (
                from x in contexto.Set<EtapaFluxoEntity>()
                where x.Etapa == EtapaDoFluxo.Qa
                    && (x.Estado == EstadoEtapa.Executando || x.Estado == EstadoEtapa.AguardandoAprovacao || x.Estado == EstadoEtapa.Bloqueada || x.Estado == EstadoEtapa.Falhou)
                join f in contexto.Set<FluxoEntity>() on x.FluxoId equals f.Id
                where f.SuperadoEm == null && f.CanceladoEm == null && ids.Contains(f.ProjetoId)
                join e in contexto.Set<EntregaEntity>() on f.EntregaId equals e.Id
                where e.Situacao == SituacaoEntrega.Aberta
                select new LinhaDoQa(f.ProjetoId, f.Id, e.PublicId, e.Nome, x.Estado))
                .ToListAsync(ct))
                .GroupBy(l => l.ProjetoId).ToDictionary(g => g.Key, g => g.OrderByDescending(l => l.FluxoId).First());

            var comFila = filas.Select(f => (f.ProjetoId, f.Ambiente)).ToHashSet();

            // HML que o Projeto não tem não vai na resposta (ADR-0023).
            var semHml = (await contexto.Set<AmbienteProjetoEntity>()
                    .Where(a => ids.Contains(a.ProjetoId) && a.Ambiente == AmbienteDeploy.Hml && !a.Habilitado)
                    .Select(a => a.ProjetoId).ToListAsync(ct))
                .ToHashSet();

            AmbienteDoPainelDto Ambiente(long projetoId, AmbienteDeploy ambiente, string? versaoLivre)
            {
                var ocupacao = ocupacoes.FirstOrDefault(o => o.ProjetoId == projetoId && o.Ambiente == ambiente);
                var fila = comFila.Contains((projetoId, ambiente));
                if (ocupacao is null)
                    return fila ? new AmbienteDoPainelDto("em-fila", null, null, null) : new AmbienteDoPainelDto("livre", null, null, versaoLivre);

                var estado = ocupacao.Estado is EstadoEtapa.Bloqueada or EstadoEtapa.Falhou ? "bloqueado" : fila ? "em-fila" : "ocupado";
                return new AmbienteDoPainelDto(estado, ocupacao.EntregaId, ocupacao.EntregaNome, null);
            }

            AmbienteDoPainelDto Qa(long projetoId)
                => qa.TryGetValue(projetoId, out var l)
                    ? new AmbienteDoPainelDto(l.Estado is EstadoEtapa.Bloqueada or EstadoEtapa.Falhou ? "bloqueado" : "ocupado", l.EntregaId, l.EntregaNome, null)
                    : new AmbienteDoPainelDto("livre", null, null, null);

            return projetos.Select(p => new ProjetoDoPainelDto(
                new IdNomeDto(p.PublicId, p.Nome), new IdNomeDto(p.AplicacaoPublicId, p.AplicacaoNome),
                Qa(p.Id), semHml.Contains(p.Id) ? null : Ambiente(p.Id, AmbienteDeploy.Hml, null), Ambiente(p.Id, AmbienteDeploy.Producao, p.Versao))).ToList();
        }

        private static async Task<IReadOnlyList<int>> PublicacoesAsync(
            IQueryable<MarcosDoFluxo> marcos, IReadOnlyList<DateTime> semanas, DateTime inicio, DateTime fim, CancellationToken ct)
        {
            var (s1, s2, s3, s4, s5, s6, s7) = (semanas[1], semanas[2], semanas[3], semanas[4], semanas[5], semanas[6], semanas[7]);
            var linhas = await marcos
                .Where(DefinicoesDoPainel.EhPublicacao)
                .Where(m => m.Prd >= inicio && m.Prd < fim)
                .GroupBy(m => (m.Prd >= s1 ? 1 : 0) + (m.Prd >= s2 ? 1 : 0) + (m.Prd >= s3 ? 1 : 0) + (m.Prd >= s4 ? 1 : 0)
                    + (m.Prd >= s5 ? 1 : 0) + (m.Prd >= s6 ? 1 : 0) + (m.Prd >= s7 ? 1 : 0))
                .Select(g => new { Indice = g.Key, Total = g.Count() })
                .ToListAsync(ct);

            return Enumerable.Range(0, semanas.Count).Select(i => linhas.Where(l => l.Indice == i).Sum(l => l.Total)).ToList();
        }

        private async Task<IReadOnlyList<GateDados>> GateAsync(
            IQueryable<MarcosDoFluxo> marcos, IReadOnlyList<DateTime> semanas, DateTime inicio, DateTime fim, CancellationToken ct)
        {
            var (s1, s2, s3, s4, s5, s6, s7) = (semanas[1], semanas[2], semanas[3], semanas[4], semanas[5], semanas[6], semanas[7]);
            var validos = marcos.Where(DefinicoesDoPainel.Vale).Select(m => m.FluxoId);
            var linhas = await DefinicoesDoPainel.Vigentes(contexto.Set<DecisaoDoGateEntity>(),
                d => validos.Contains(d.FluxoId) && d.DecididaEm >= inicio && d.DecididaEm < fim
                    && (d.Decisao == DecisaoGate.Liberado || d.Decisao == DecisaoGate.Bloqueado))
                .GroupBy(d => new
                {
                    Indice = (d.DecididaEm >= s1 ? 1 : 0) + (d.DecididaEm >= s2 ? 1 : 0) + (d.DecididaEm >= s3 ? 1 : 0) + (d.DecididaEm >= s4 ? 1 : 0)
                        + (d.DecididaEm >= s5 ? 1 : 0) + (d.DecididaEm >= s6 ? 1 : 0) + (d.DecididaEm >= s7 ? 1 : 0),
                    d.Decisao
                })
                .Select(g => new { g.Key.Indice, g.Key.Decisao, Total = g.Count() })
                .ToListAsync(ct);

            return Enumerable.Range(0, semanas.Count)
                .Select(i => new GateDados(
                    linhas.Where(l => l.Indice == i && l.Decisao == DecisaoGate.Liberado).Sum(l => l.Total),
                    linhas.Where(l => l.Indice == i && l.Decisao == DecisaoGate.Bloqueado).Sum(l => l.Total)))
                .ToList();
        }

        // Média e amostra dos Fluxos que valem, com a Etapa concluída dentro da janela e o intervalo definido.
        private static async Task<TempoMedioDoPainel> MediaAsync(
            IQueryable<MarcosDoFluxo> marcos,
            Expression<Func<MarcosDoFluxo, DateTime?>> conclusao,
            Expression<Func<MarcosDoFluxo, double?>> horas,
            DateTime inicio,
            DateTime fim,
            CancellationToken ct)
        {
            var naJanela = Expression.Lambda<Func<MarcosDoFluxo, bool>>(
                Expression.AndAlso(
                    Expression.GreaterThanOrEqual(conclusao.Body, Expression.Constant((DateTime?)inicio, typeof(DateTime?))),
                    Expression.LessThan(conclusao.Body, Expression.Constant((DateTime?)fim, typeof(DateTime?)))),
                conclusao.Parameters);

            var resultado = await marcos
                .Where(DefinicoesDoPainel.Vale)
                .Where(naJanela)
                .Select(horas)
                .Where(h => h != null)
                .GroupBy(_ => 1)
                .Select(g => new { Amostra = g.Count(), Horas = g.Average(h => h) })
                .FirstOrDefaultAsync(ct);

            return resultado is null ? new TempoMedioDoPainel(null, 0) : new TempoMedioDoPainel(resultado.Horas, resultado.Amostra);
        }
    }
}
