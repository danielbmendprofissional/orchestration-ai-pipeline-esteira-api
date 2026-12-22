using Esteira.Domain.Entregas;

namespace Esteira.Application.Entregas.Queries.Painel
{
    // X2: a consulta do painel; as regras (o que vale, horas, decisão vigente) estão em `DefinicoesDoPainel`, no Domain.
    public static class MarcosDoPainel
    {
        // Os marcos de cada Fluxo das Entregas dadas (todos, valendo ou não: o filtro é `Vale`). A conclusão de uma Etapa é a
        // última atualização dela já `Concluido` (a reexecutada vale pela última).
        public static IQueryable<MarcosDoFluxo> Dos(IQueryable<EntregaEntity> entregas)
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
    }
}
