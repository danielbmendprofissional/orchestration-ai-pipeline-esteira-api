using System.Linq.Expressions;
using Esteira.Domain.Analises;
using Esteira.Domain.Entregas;

namespace Esteira.Application.Entregas.Queries.Painel
{
    // X2: as Etapas do tempo por Etapa, na ordem do painel.
    public enum EtapaDoPainel { Abertura, Qa, Hml, Prd, Liberacao }

    // Um Fluxo com as datas de conclusão de cada Etapa (nulo = não concluída, inclusive pulada) e o que o exclui das contas.
    public sealed record MarcosDoFluxo(
        long FluxoId,
        DateTime AbertaEm,
        DateTime? Abertura,
        DateTime? Qa,
        DateTime? Hml,
        DateTime? Prd,
        DateTime? Liberacao,
        bool Superado,
        bool EntregaCancelada,
        bool FluxoCancelado = false)
    {
        // Só para a projeção por inicializador de membros (o EF não compõe filtro sobre construtor com subconsulta).
        public MarcosDoFluxo() : this(0, default, null, null, null, null, null, false, false, false) { }
    }

    // X2 (spec 18, "Backend"): as definições do painel, uma só vez. Escritas como expressões para a API traduzi-las em SQL
    // (agregação no banco) e os testes executarem a mesma regra.
    public static class DefinicoesDoPainel
    {
        // Fluxo superado, Fluxo cancelado (E6) e Entrega cancelada não contam em publicação, tempo nem gate.
        public static readonly Expression<Func<MarcosDoFluxo, bool>> Vale = m => !m.Superado && !m.FluxoCancelado && !m.EntregaCancelada;

        // Publicação: Fluxo que vale com a Etapa `prd` Concluido; a data é a conclusão dela.
        public static readonly Expression<Func<MarcosDoFluxo, bool>> EhPublicacao = m => !m.Superado && !m.FluxoCancelado && !m.EntregaCancelada && m.Prd != null;

        // Tempo até produção: da abertura da Entrega à conclusão de `prd`.
        public static readonly Expression<Func<MarcosDoFluxo, double?>> HorasAteProducao =
            m => m.Prd == null ? null : (double?)(m.Prd.Value - m.AbertaEm).TotalHours;

        // Bloqueada ou com falha: Etapa `Bloqueada` ou `Falhou`. Vale para Entrega aberta, em Fluxo não superado (quem usa filtra o Fluxo).
        public static readonly Expression<Func<EtapaFluxoEntity, bool>> EtapaComProblema =
            x => x.Estado == EstadoEtapa.Bloqueada || x.Estado == EstadoEtapa.Falhou;

        // Quando a Etapa concluiu (a data que a coloca numa semana); nulo se não concluiu ou foi pulada.
        public static Expression<Func<MarcosDoFluxo, DateTime?>> ConclusaoDa(EtapaDoPainel etapa) => etapa switch
        {
            EtapaDoPainel.Abertura => m => m.Abertura,
            EtapaDoPainel.Qa => m => m.Qa,
            EtapaDoPainel.Hml => m => m.Hml,
            EtapaDoPainel.Prd => m => m.Prd,
            _ => m => m.Prd == null ? null : m.Liberacao
        };

        // Tempo até concluir a Etapa: da conclusão da anterior (a mais próxima concluída; Etapa pulada é ignorada) à própria.
        public static Expression<Func<MarcosDoFluxo, double?>> HorasDa(EtapaDoPainel etapa) => etapa switch
        {
            EtapaDoPainel.Abertura => m => m.Abertura == null ? null : (double?)(m.Abertura.Value - m.AbertaEm).TotalHours,
            EtapaDoPainel.Qa => m => m.Qa == null ? null : (double?)(m.Qa.Value - (m.Abertura ?? m.AbertaEm)).TotalHours,
            EtapaDoPainel.Hml => m => m.Hml == null ? null : (double?)(m.Hml.Value - (m.Qa ?? m.Abertura ?? m.AbertaEm)).TotalHours,
            EtapaDoPainel.Prd => m => m.Prd == null ? null : (double?)(m.Prd.Value - (m.Hml ?? m.Qa ?? m.Abertura ?? m.AbertaEm)).TotalHours,
            _ => m => m.Prd == null || m.Liberacao == null ? null : (double?)(m.Liberacao.Value - m.Prd.Value).TotalHours
        };

        // Os marcos de cada Fluxo das Entregas dadas (todos, valendo ou não: o filtro é `Vale`). A conclusão de uma Etapa é a
        // última atualização dela já `Concluido` (a reexecutada vale pela última).
        public static IQueryable<MarcosDoFluxo> Marcos(IQueryable<EntregaEntity> entregas)
            => entregas.SelectMany(e => e.Fluxos, (e, f) => new MarcosDoFluxo
            {
                FluxoId = f.Id,
                AbertaEm = e.AbertaEm,
                Abertura = f.Etapas.Where(x => x.Etapa == EtapaDoFluxo.Abertura && x.Estado == EstadoEtapa.Concluido).Select(x => (DateTime?)x.AtualizadaEm).FirstOrDefault(),
                Qa = f.Etapas.Where(x => x.Etapa == EtapaDoFluxo.Qa && x.Estado == EstadoEtapa.Concluido).Select(x => (DateTime?)x.AtualizadaEm).FirstOrDefault(),
                Hml = f.Etapas.Where(x => x.Etapa == EtapaDoFluxo.Hml && x.Estado == EstadoEtapa.Concluido).Select(x => (DateTime?)x.AtualizadaEm).FirstOrDefault(),
                Prd = f.Etapas.Where(x => x.Etapa == EtapaDoFluxo.Prd && x.Estado == EstadoEtapa.Concluido).Select(x => (DateTime?)x.AtualizadaEm).FirstOrDefault(),
                Liberacao = e.LiberacaoDecididaEm,
                Superado = f.SuperadoEm != null,
                EntregaCancelada = e.Situacao == SituacaoEntrega.Cancelada,
                FluxoCancelado = f.CanceladoEm != null
            });

        // Gate = a decisão vigente: a última gravada por Fluxo, Ambiente e Momento (empate: a de maior Id). O índice único da tabela inclui
        // o pipeline (várias linhas por chave), então a regra "última por chave" é necessária. `filtro` (escopo, janela, decisão) vale só
        // para a linha candidata e vem antes da subconsulta, que só corre para quem passou; a subconsulta olha todas as linhas da chave
        // (a vigente pode estar fora da janela) e usa o índice por `FluxoId`.
        // `Avisou` não entra no painel: não é nem liberação nem bloqueio (quem chama filtra por Liberado/Bloqueado).
        public static IQueryable<DecisaoDoGateEntity> Vigentes(IQueryable<DecisaoDoGateEntity> decisoes, Expression<Func<DecisaoDoGateEntity, bool>> filtro)
            => decisoes.Where(filtro).Where(d => !decisoes.Any(o => o.FluxoId == d.FluxoId && o.Ambiente == d.Ambiente && o.Momento == d.Momento
                && (o.DecididaEm > d.DecididaEm || (o.DecididaEm == d.DecididaEm && o.Id > d.Id))));
    }
}
