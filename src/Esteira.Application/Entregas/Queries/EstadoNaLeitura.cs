using Esteira.Application.Entregas.Queries.Obter;
using Esteira.Domain.Entregas;

namespace Esteira.Application.Entregas.Queries
{
    // Regra única do estado e da vez nas duas leituras (a da Entrega e a da lista, E1c), com as flags de cada fatia.
    // E6 e E7 só valem com a E4; desligadas, rollback e Liberação não entram na conta.
    internal sealed record EstadoNaLeitura(bool E4, bool E6, bool E7)
    {
        public static EstadoNaLeitura De(IOpcoesDaOrquestracao? opcoes)
        {
            var e4 = opcoes?.E4Ligada ?? false;
            return new EstadoNaLeitura(e4, e4 && opcoes!.E6Ligada, e4 && opcoes!.E7Ligada);
        }

        public EstadoDaEntrega DaEntrega(
            EntregaEntity entrega, IReadOnlyList<RollbackDoProjetoEntity> rollbacks, IReadOnlyList<LiberacaoDaFatiaEntity> liberacoes)
        {
            // `null` sem E6: o rollback não entra na conta (nem como "concluída com rollback").
            var emRollback = E6 ? LeituraDoCancelamentoERollback.FluxosEmRollback(entrega, rollbacks) : null;
            // Só as Fatias escolhidas na decisão contam (Liberar depois não entra no estado da Entrega).
            if (!E7)
                return entrega.EstadoSemLiberacao(emRollback);

            var estado = entrega.EstadoComLiberacao([.. liberacoes.Where(l => l.DecididaEm is not null && !l.LiberadaDepois).Select(l => l.Estado)], emRollback);
            // O que foi à produção e voltou continua dito: excluir a Fatia depois não esconde o rollback.
            return estado.Estado is not (EstadoEntrega.EmRollback or EstadoEntrega.Revertida) && TodasExcluidas(entrega, liberacoes)
                ? new EstadoDaEntrega(EstadoEntrega.Excluida, null)
                : estado;
        }

        // Não sobrou Fatia: todas as da Entrega foram excluídas.
        private static bool TodasExcluidas(EntregaEntity entrega, IReadOnlyList<LiberacaoDaFatiaEntity> liberacoes)
        {
            var excluidas = liberacoes.Where(l => l.Estado == EstadoLiberacao.Excluida).Select(l => l.CodigoFatia).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var daEntrega = entrega.Fluxos.SelectMany(f => f.Fatias).Select(f => f.CodigoFatia).ToList();
            return daEntrega.Count > 0 && daEntrega.All(excluidas.Contains);
        }

        // `naFila`: há entrada na fila para o Fluxo (só conta com a E4 e o Fluxo vivo).
        public EstadoDoFluxo DoFluxo(FluxoEntity fluxo, bool naFila, IReadOnlyList<RollbackDoProjetoEntity> rollbacks)
            => EstadoDoFluxo.Calcular(fluxo, emFila: E4 && fluxo.Vivo && naFila,
                projetoEmRollback: E6 && LeituraDoCancelamentoERollback.RollbackPendente(rollbacks, fluxo.ProjetoId));
    }
}
