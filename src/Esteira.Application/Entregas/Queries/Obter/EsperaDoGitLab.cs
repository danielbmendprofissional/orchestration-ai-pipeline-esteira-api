using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;

namespace Esteira.Application.Entregas.Queries.Obter
{
    // A pessoa agiu e a tela ainda não mudou: a Ação está na fila do bot, ou o GitLab ainda não avisou a Etapa.
    public static class EsperaDoGitLab
    {
        // Passado isso, o aviso some: o que travou aparece pelos estados e botões da própria Etapa.
        public static readonly TimeSpan Limite = TimeSpan.FromMinutes(2);

        public static readonly TipoAcaoBot[] Tipos =
            [TipoAcaoBot.DispararFluxo, TipoAcaoBot.Promover, TipoAcaoBot.Reexecutar, TipoAcaoBot.Liberar, TipoAcaoBot.AplicarFlags, TipoAcaoBot.Reverter];

        public static bool De(FluxoEntity fluxo, IReadOnlyList<AcaoBotEntity>? acoes, DateTime agora)
            => acoes?.Any(a => a.FluxoId == fluxo.Id && Tipos.Contains(a.Tipo) && agora - a.AtualizadaEm < Limite && a.Estado switch
            {
                EstadoAcaoBot.Pedida or EstadoAcaoBot.Executando => true,
                // Pipeline criada: falta o webhook mexer na Etapa do Ambiente.
                EstadoAcaoBot.Confirmada => fluxo.Etapas.Any(e => e.Etapa == EtapaDe(a) && e.AtualizadaEm <= a.AtualizadaEm),
                _ => false
            }) == true;

        private static EtapaDoFluxo? EtapaDe(AcaoBotEntity acao) => acao.Tipo is not (TipoAcaoBot.DispararFluxo or TipoAcaoBot.Promover or TipoAcaoBot.Reexecutar)
            ? null
            : acao.Ambiente switch
            {
                Domain.Aplicacoes.AmbienteDeploy.Qa => EtapaDoFluxo.Qa,
                Domain.Aplicacoes.AmbienteDeploy.Hml => EtapaDoFluxo.Hml,
                Domain.Aplicacoes.AmbienteDeploy.Producao => EtapaDoFluxo.Prd,
                _ => null
            };
    }
}
