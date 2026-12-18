using Esteira.Application.Aplicacoes;
using Esteira.Application.Common.Extensions;
using Esteira.Application.Entregas.Aprovacoes;
using Esteira.Application.Entregas.Rollback;
using Esteira.Domain.Entregas;

namespace Esteira.Application.Entregas.Queries.Obter
{
    // E6.5: o que a leitura da Entrega acrescenta com Features:E6 (Cancelamento, Rollback, `contract` e as permissões novas). Mesmas condições das rotas.
    internal static class LeituraDoCancelamentoERollback
    {
        private const string Papel = "acesso.papel-insuficiente";
        private const string JaEmRollback = "rollback.ja-em-rollback";

        public static bool ProjetoEmRollback(IReadOnlyList<RollbackDoProjetoEntity> rollbacks, long projetoId)
            => rollbacks.Any(r => r.ProjetoId == projetoId && r.Aberto);

        // Fluxos revertidos cujo Projeto ainda está em rollback (alimenta o estado em-rollback da Entrega).
        public static IReadOnlyCollection<long> FluxosEmRollback(EntregaEntity entrega, IReadOnlyList<RollbackDoProjetoEntity> rollbacks)
            => [.. entrega.Fluxos.Where(f => f.Revertido && ProjetoEmRollback(rollbacks, f.ProjetoId)).Select(f => f.Id)];

        public static CancelamentoDoFluxoDto? Cancelamento(FluxoEntity fluxo)
            => fluxo is { Cancelado: true, DestinoDoCodigo: { } destino }
                ? new CancelamentoDoFluxoDto(EnumKebab.Texto(destino), fluxo.MotivoCancelamento ?? string.Empty, fluxo.CanceladoPorNome ?? string.Empty, fluxo.CanceladoEm!.Value)
                : null;

        // O rollback mais recente do Fluxo (por Id: o Reexecutar mantém o mesmo; um Fluxo só é revertido uma vez).
        public static RollbackDoFluxoDto? Rollback(FluxoEntity fluxo, IReadOnlyList<RollbackDoProjetoEntity> rollbacks)
            => rollbacks.Where(r => r.FluxoRevertidoId == fluxo.Id).OrderByDescending(r => r.Id).FirstOrDefault() is { } r
                ? new RollbackDoFluxoDto(EnumKebab.Texto(r.Estado), r.ShaAlvo, r.Motivo, r.PedidoPorNome, r.ContractIgnorado)
                : null;

        public static PermissoesDoFluxoDto Permissoes(
            PermissoesDoFluxoDto basica, EntregaEntity entrega, FluxoEntity fluxo, AcessoAplicacao acesso, IReadOnlyList<RollbackDoProjetoEntity> rollbacks)
        {
            var motivos = new Dictionary<string, string>();

            string? cancelar = !acesso.Pode(OperacaoAplicacao.CancelarFluxo) ? Papel
                : entrega.Situacao != SituacaoEntrega.Aberta ? "cancelamento.fluxo-invalido"
                : fluxo.PodeCancelar() is { IsSuccess: false } c ? c.Errors[0].Code : null;

            string? reverter = !acesso.Pode(OperacaoAplicacao.ReverterProducao) ? Papel
                : ProjetoEmRollback(rollbacks, fluxo.ProjetoId) ? JaEmRollback
                : RegrasDoRollback.PodeReverter(fluxo) is { IsSuccess: false } r ? r.Errors[0].Code : null;

            var publicados = entrega.Fluxos.Where(f => RegrasDoRollback.PodeReverter(f).IsSuccess).ToList();
            string? voltar = !acesso.Pode(OperacaoAplicacao.ReverterProducao) ? Papel
                : publicados.Any(f => ProjetoEmRollback(rollbacks, f.ProjetoId)) ? JaEmRollback
                : publicados.Count < 2 ? RollbackErros.EntregaSemFluxoPublicado.Code : null;

            if (cancelar is not null) motivos["cancelar"] = cancelar;
            if (reverter is not null) motivos["reverter"] = reverter;
            if (voltar is not null) motivos["voltarEntrega"] = voltar;

            return basica with
            {
                PodeCancelar = cancelar is null,
                PodeReverter = reverter is null,
                PodeVoltarEntrega = voltar is null,
                MotivoDeNaoPoder = motivos
            };
        }
    }
}
