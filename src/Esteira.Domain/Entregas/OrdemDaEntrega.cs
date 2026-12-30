namespace Esteira.Domain.Entregas
{
    // ADR-0028: dentro de uma Entrega, o Fluxo de um Projeto só anda depois dos Fluxos dos Projetos de que ele depende.
    public static class OrdemDaEntrega
    {
        // Projeto que ainda falta para o qa deste Fluxo poder disparar: o deploy dele no qa não terminou. Nulo = pode disparar.
        public static long? EsperaParaDisparar(
            FluxoEntity fluxo, IEnumerable<FluxoEntity> daEntrega, IEnumerable<(long ProjetoId, long DependeDeProjetoId)> arestas)
            => Primeiro(fluxo, daEntrega, arestas, dono => dono.Etapa(EtapaDoFluxo.Qa).Estado
                is EstadoEtapa.AguardandoAprovacao or EstadoEtapa.Concluido or EstadoEtapa.Pulada);

        // Projeto que ainda falta para esta Etapa poder ser aprovada (qa e hml) ou confirmada (produção). Nulo = pode.
        public static long? EsperaParaDecidir(
            FluxoEntity fluxo, EtapaDoFluxo etapa, IEnumerable<FluxoEntity> daEntrega, IEnumerable<(long ProjetoId, long DependeDeProjetoId)> arestas)
            => Primeiro(fluxo, daEntrega, arestas, dono => etapa == EtapaDoFluxo.Prd
                ? dono.Etapa(EtapaDoFluxo.Prd).Estado == EstadoEtapa.Concluido
                : dono.Etapa(etapa).Estado is EstadoEtapa.Concluido or EstadoEtapa.Pulada);

        private static long? Primeiro(
            FluxoEntity fluxo, IEnumerable<FluxoEntity> daEntrega, IEnumerable<(long ProjetoId, long DependeDeProjetoId)> arestas,
            Func<FluxoEntity, bool> pronto)
        {
            var dependeDe = arestas.Where(a => a.ProjetoId == fluxo.ProjetoId).Select(a => a.DependeDeProjetoId).ToHashSet();
            return daEntrega.Where(f => f.Vivo && dependeDe.Contains(f.ProjetoId) && !pronto(f))
                .OrderBy(f => f.ProjetoId).Select(f => (long?)f.ProjetoId).FirstOrDefault();
        }
    }
}
