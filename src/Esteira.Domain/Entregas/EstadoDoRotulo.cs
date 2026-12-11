using Esteira.Domain.Fatias;

namespace Esteira.Domain.Entregas
{
    public enum EstadoRotulo { NaoAplicavel, Pendente, Aplicando, Aplicado, Falhou }

    // E4b: o estado do rótulo é calculado, nunca gravado. `ultimaAcao` é a Ação `rotular` mais recente do Fluxo (a tentativa atual).
    public static class EstadoDoRotulo
    {
        public static EstadoRotulo Calcular(FluxoEntity fluxo, AcaoBotEntity? ultimaAcao, bool flagLigada)
        {
            if (!flagLigada || fluxo.Versao is null)
                return EstadoRotulo.NaoAplicavel;
            if (fluxo.RotuladoEm is not null)
                return EstadoRotulo.Aplicado;
            if (fluxo.RotuloFalhouEm is not null || ultimaAcao?.Estado is EstadoAcaoBot.Falhou or EstadoAcaoBot.Cancelada)
                return EstadoRotulo.Falhou;

            return ultimaAcao?.Estado is EstadoAcaoBot.Pedida or EstadoAcaoBot.Executando or EstadoAcaoBot.Confirmada
                ? EstadoRotulo.Aplicando
                : EstadoRotulo.Pendente;
        }
    }
}
