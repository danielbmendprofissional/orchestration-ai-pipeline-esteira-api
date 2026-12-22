using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Fatias;

namespace Esteira.Domain.Entregas
{
    // X6 (critério 8): quando o Reexecutar de uma Etapa é recusado. Um predicado só para a rota e para a leitura (`podeReexecutar`).
    public static class RegrasDaReexecucao
    {
        // Chave da Ação `reexecutar` da tentativa atual, a que pode travar o segundo clique. Nula quando não há o que consultar.
        public static string? ChaveDaTentativaAtual(long aplicacaoId, FluxoEntity fluxo, EtapaFluxoEntity etapa)
            => etapa.Estado == EstadoEtapa.Falhou && etapa.TentativasDeDisparo > 0 && AmbienteDa(etapa.Etapa) is { } ambiente
                ? AcaoBotEntity.MontarChaveDeFluxo(aplicacaoId, fluxo.Id, TipoAcaoBot.Reexecutar, ambiente, etapa.TentativasDeDisparo)
                : null;

        // O estado `falhou` é conferido à parte (EtapaFluxoEntity.Reexecutar recusa os outros).
        public static bool Recusa(
            FluxoEntity fluxo, EtapaFluxoEntity etapa, bool daPropriaEsteira, AcaoBotEntity? tentativaAtual, DateTime agora, TimeSpan prazo)
        {
            // ADR-0025: os repositórios da própria Esteira ficam fora do esquema.
            if (!fluxo.Operavel || daPropriaEsteira || AmbienteDa(etapa.Etapa) is null)
                return true;

            // Reexecução em curso: outra chamada criaria um segundo deploy simultâneo. Confirmada também conta enquanto a nova pipeline não
            // chegou à Etapa (o esteira-abrir leva a Etapa a `executando` com o id dela), mas só até o prazo (a pipeline nova que falha antes
            // disso solta pelo webhook).
            return etapa.Estado == EstadoEtapa.Falhou
                && (tentativaAtual is { Estado: EstadoAcaoBot.Pedida or EstadoAcaoBot.Executando }
                    || tentativaAtual is { Estado: EstadoAcaoBot.Confirmada, PipelineId: { } nova } && nova != etapa.PipelineGitLabId
                        && agora - tentativaAtual.AtualizadaEm < prazo);
        }

        private static AmbienteDeploy? AmbienteDa(EtapaDoFluxo etapa) => etapa switch
        {
            EtapaDoFluxo.Qa => AmbienteDeploy.Qa,
            EtapaDoFluxo.Hml => AmbienteDeploy.Hml,
            EtapaDoFluxo.Prd => AmbienteDeploy.Producao,
            _ => null
        };
    }
}
