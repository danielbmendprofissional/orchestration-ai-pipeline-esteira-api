using Esteira.Application.Entregas;
using Microsoft.Extensions.Configuration;

namespace Esteira.IoC
{
    // Opções da orquestração do Fluxo (E4), lidas da configuração a cada uso:
    //   Features:E4                              `true` liga (ausente = desligado)
    //   Features:E4b                             `true` liga o número X.Y.Z na reserva da produção (ausente = desligado; exige Features:E4)
    //   Features:E7                              `true` liga a Liberação e o estado do flag de produção no banco (ausente = desligado; exige Features:E4)
    //   Features:E6                              `true` liga o Cancelamento e o Rollback (ausente = desligado; exige Features:E4)
    //   Features:X4                              `true` liga os backups pré-publicação (ausente = desligado)
    //   Flags:IntervaloDeLeituraMinutos          padrão 15: cadência do leitor de divergência dos flags de produção (E7)
    //   Deploy:Repositorio                       caminho do repositório de deploy (GitOps) onde o leitor lê o features.env
    //   Deploy:Branch                            padrão main: a branch que o Argo observa
    //   Orquestracao:PrazoDaReexecucaoMinutos    padrão 15: depois disso sem esteira-abrir a Reexecução deixa de travar a Etapa
    //   Orquestracao:IntervaloDaReconciliacaoSegundos  padrão 300: varredura que libera a produção ocupada por Fluxo terminal
    //   Orquestracao:ReaproveitarArtefatoNoQa    `true` faz o Reexecutar do qa reaproveitar a imagem (padrão desligada; exige template-ci#2)
    public sealed class OpcoesDaOrquestracao(IConfiguration configuracao) : IOpcoesDaOrquestracao
    {
        public bool E4Ligada => bool.TryParse(configuracao["Features:E4"], out var ligado) && ligado;

        public int PrazoDaReexecucaoMinutos => Positivo("Orquestracao:PrazoDaReexecucaoMinutos", 15);

        public int IntervaloDaReconciliacaoSegundos => Positivo("Orquestracao:IntervaloDaReconciliacaoSegundos", 300);

        public bool ReaproveitarArtefatoNoQa => bool.TryParse(configuracao["Orquestracao:ReaproveitarArtefatoNoQa"], out var ligado) && ligado;

        public bool E4bLigada => E4Ligada && bool.TryParse(configuracao["Features:E4b"], out var ligado) && ligado;

        public bool X4Ligada => bool.TryParse(configuracao["Features:X4"], out var ligado) && ligado;

        public bool E5Ligada => E4Ligada && bool.TryParse(configuracao["Features:E5"], out var ligado) && ligado;

        public bool E7Ligada => E4Ligada && bool.TryParse(configuracao["Features:E7"], out var ligado) && ligado;

        public bool E6Ligada => E4Ligada && bool.TryParse(configuracao["Features:E6"], out var ligado) && ligado;

        public bool E3cLigada => bool.TryParse(configuracao["Features:E3c"], out var ligado) && ligado;

        public bool E7bLigada => E7Ligada && bool.TryParse(configuracao["Features:E7b"], out var ligado) && ligado;

        public int IntervaloDeLeituraDeFlagsMinutos => Positivo("Flags:IntervaloDeLeituraMinutos", 15);

        public string RepositorioDeDeploy => configuracao["Deploy:Repositorio"]?.Trim() ?? string.Empty;

        public string BranchDeDeploy => string.IsNullOrWhiteSpace(configuracao["Deploy:Branch"]) ? "main" : configuracao["Deploy:Branch"]!.Trim();

        private int Positivo(string chave, int padrao) => int.TryParse(configuracao[chave], out var valor) && valor > 0 ? valor : padrao;
    }
}
