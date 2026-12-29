using Esteira.Application.Entregas.Queries.Obter;
using Esteira.Domain.Entregas;

namespace Esteira.Application.Entregas.Queries
{
    // Ambiente que o Projeto não tem não aparece na tela. O banco continua guardando a Etapa pulada, para o Fluxo e a auditoria.
    public static class EtapasNaLeitura
    {
        public const string MotivoDoHmlDesligado = "HML desligado no cadastro do Projeto";

        public static IEnumerable<EtapaFluxoEntity> Visiveis(FluxoEntity fluxo, ProjetoDoFluxo? projeto)
            => fluxo.Etapas.Where(e => !SemHml(e, projeto)).OrderBy(e => e.Etapa);

        // Etapa que já rodou fica, mesmo que o HML seja desligado depois.
        private static bool SemHml(EtapaFluxoEntity etapa, ProjetoDoFluxo? projeto)
            => etapa.Etapa == EtapaDoFluxo.Hml
                && (etapa.PuladaMotivo == MotivoDoHmlDesligado
                    || (projeto?.HmlDesligado == true && etapa.Estado is EstadoEtapa.NaoIniciado or EstadoEtapa.Pulada));
    }
}
