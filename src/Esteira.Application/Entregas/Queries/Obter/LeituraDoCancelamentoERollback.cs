using Esteira.Application.Aplicacoes;
using Esteira.Application.Common.Extensions;
using Esteira.Application.Entregas.Aprovacoes;
using Esteira.Application.Entregas.Rollback;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;

namespace Esteira.Application.Entregas.Queries.Obter
{
    // E6.5: o que a leitura da Entrega acrescenta com Features:E6 (Cancelamento, Rollback, `contract` e as permissões novas). Mesmas condições das rotas.
    internal static class LeituraDoCancelamentoERollback
    {
        private const string Papel = "acesso.papel-insuficiente";
        private const string JaEmRollback = "rollback.ja-em-rollback";

        // Rollback do Projeto ainda rodando ou falho: é o "em rollback" (trava e tela). Concluído, o Projeto está livre e a Entrega
        // fica concluída com rollback.
        public static bool RollbackPendente(IReadOnlyList<RollbackDoProjetoEntity> rollbacks, long projetoId)
            => rollbacks.Any(r => r.ProjetoId == projetoId && r.Trava);

        public static IReadOnlyCollection<long> FluxosEmRollback(EntregaEntity entrega, IReadOnlyList<RollbackDoProjetoEntity> rollbacks)
            => [.. entrega.Fluxos.Where(f => f.Revertido && RollbackPendente(rollbacks, f.ProjetoId)).Select(f => f.Id)];

        public static CancelamentoDoFluxoDto? Cancelamento(FluxoEntity fluxo)
            => fluxo is { Cancelado: true, DestinoDoCodigo: { } destino }
                ? new CancelamentoDoFluxoDto(EnumKebab.Texto(destino), fluxo.MotivoCancelamento ?? string.Empty, fluxo.CanceladoPorNome ?? string.Empty, fluxo.CanceladoEm!.Value)
                : null;

        // O rollback mais recente do Fluxo (por Id: o Reexecutar mantém o mesmo; um Fluxo só é revertido uma vez).
        public static RollbackDoFluxoDto? Rollback(
            FluxoEntity fluxo, IReadOnlyList<RollbackDoProjetoEntity> rollbacks, string? pipelineUrl = null)
            => rollbacks.Where(r => r.FluxoRevertidoId == fluxo.Id).OrderByDescending(r => r.Id).FirstOrDefault() is { } r
                ? new RollbackDoFluxoDto(EnumKebab.Texto(r.Estado), r.ShaAlvo, r.Motivo, r.PedidoPorNome, r.ContractIgnorado, pipelineUrl)
                : null;

        public static DatasDoRollbackDto? Datas(FluxoEntity fluxo, Contexto contexto)
            => contexto.Rollbacks.Where(r => r.FluxoRevertidoId == fluxo.Id).OrderByDescending(r => r.Id).FirstOrDefault() is { } r
                ? new DatasDoRollbackDto(r.PedidoEm, r.ConcluidoEm, contexto.FluxosDosProjetos.FirstOrDefault(f => f.Id == r.FluxoAlvoId)?.Versao)
                : null;

        // O que a leitura precisa além da Entrega: Fluxos dos Projetos (alvo, `contract`, "mais recente"), dependências e os Projetos (DaPropriaEsteira).
        public sealed record Contexto(
            IReadOnlyList<RollbackDoProjetoEntity> Rollbacks, IReadOnlyList<FluxoEntity> FluxosDosProjetos,
            IReadOnlyList<(long ProjetoId, long DependeDeProjetoId)> Dependencias, IReadOnlyDictionary<long, ProjetoDoFluxo> Projetos);

        // O alvo que o rollback do Fluxo teria (mesmas recusas do pedido: mais recente em produção, alvo existente); nulo quando não há.
        private static Result<AlvoDoRollback> EscolherAlvo(FluxoEntity fluxo, Contexto contexto)
        {
            var doProjeto = contexto.FluxosDosProjetos.Where(f => f.ProjetoId == fluxo.ProjetoId).ToList();
            var recente = RegrasDoRollback.PodeReverterNoProjeto(fluxo, doProjeto);
            return recente.IsSuccess ? RegrasDoRollback.EscolherAlvo(fluxo, doProjeto) : Result<AlvoDoRollback>.Falha([.. recente.Errors]);
        }

        public static AlvoDoRollbackDto? Alvo(FluxoEntity fluxo, Contexto contexto)
        {
            if (contexto.Projetos.GetValueOrDefault(fluxo.ProjetoId)?.DaPropriaEsteira == true)
                return null;

            var alvo = EscolherAlvo(fluxo, contexto);
            return alvo.IsSuccess
                ? new AlvoDoRollbackDto(alvo.Value.Sha, contexto.FluxosDosProjetos.FirstOrDefault(f => f.Id == alvo.Value.FluxoId)?.Versao)
                : null;
        }

        public static PermissoesDoFluxoDto Permissoes(
            PermissoesDoFluxoDto basica, EntregaEntity entrega, FluxoEntity fluxo, AcessoAplicacao acesso, Contexto contexto)
        {
            var rollbacks = contexto.Rollbacks;
            var motivos = new Dictionary<string, string>();

            string? cancelar = !acesso.Pode(OperacaoAplicacao.CancelarFluxo) ? Papel
                : entrega.Situacao != SituacaoEntrega.Aberta ? "cancelamento.fluxo-invalido"
                : fluxo.PodeCancelar() is { IsSuccess: false } c ? c.Errors[0].Code : null;

            // Desvincular = cancelar só este Fluxo e deixar os outros vivos: precisa de outro vivo e nenhum que fica dependendo do cancelado.
            var outros = entrega.Fluxos.Where(f => f.Id != fluxo.Id && f.Vivo).ToList();
            string? desvincular = cancelar is not null ? cancelar
                : outros.Count == 0 ? "cancelamento.fluxo-invalido"
                : RegrasDoCancelamento.AlgumDependeDoCancelado(fluxo.ProjetoId, outros.Select(f => f.ProjetoId), contexto.Dependencias) ? "cancelamento.dependente"
                : null;

            // Cancelar a Entrega inteira: todo Fluxo vivo precisa passar PodeCancelar.
            string? cancelarEntrega = !acesso.Pode(OperacaoAplicacao.CancelarFluxo) ? Papel
                : entrega.Situacao != SituacaoEntrega.Aberta ? "cancelamento.fluxo-invalido"
                : entrega.Fluxos.Where(f => f.Vivo).Select(f => f.PodeCancelar()).FirstOrDefault(r => !r.IsSuccess) is { } falha ? falha.Errors[0].Code
                : !entrega.Fluxos.Any(f => f.Vivo) ? "cancelamento.fluxo-invalido" : null;

            string? reverter = !acesso.Pode(OperacaoAplicacao.ReverterProducao) ? Papel
                : RollbackPendente(rollbacks, fluxo.ProjetoId) ? JaEmRollback
                : MotivoDeNaoReverter(fluxo, acesso, contexto);

            var publicados = entrega.Fluxos.Where(f => RegrasDoRollback.EhPublicadoParaVoltar(f) && contexto.Projetos.GetValueOrDefault(f.ProjetoId)?.DaPropriaEsteira != true).ToList();
            string? voltar = !acesso.Pode(OperacaoAplicacao.ReverterProducao) ? Papel
                : publicados.Any(f => RollbackPendente(rollbacks, f.ProjetoId)) ? JaEmRollback
                : !RegrasDoRollback.PodeVoltarEntrega(publicados.Count) ? RollbackErros.EntregaSemFluxoPublicado.Code : null;

            if (cancelar is not null) motivos["cancelar"] = cancelar;
            if (desvincular is not null) motivos["desvincular"] = desvincular;
            if (cancelarEntrega is not null) motivos["cancelarEntrega"] = cancelarEntrega;
            if (reverter is not null) motivos["reverter"] = reverter;
            if (voltar is not null) motivos["voltarEntrega"] = voltar;

            return basica with
            {
                PodeCancelar = cancelar is null,
                PodeDesvincular = desvincular is null,
                PodeCancelarEntrega = cancelarEntrega is null,
                PodeReverter = reverter is null,
                PodeVoltarEntrega = voltar is null,
                MotivoDeNaoPoder = motivos
            };
        }

        // As recusas da rota que não dependem de quem pede nem do estado do Projeto: Fluxo (mais recente em produção), Projeto da Esteira, alvo e `contract`
        // (o MOR segue com `contract`, então o botão aparece para ele).
        private static string? MotivoDeNaoReverter(FluxoEntity fluxo, AcessoAplicacao acesso, Contexto contexto)
        {
            // Projeto da Esteira primeiro: com Fluxo que não é o mais recente, o front precisa do código que o identifica como Esteira.
            if (contexto.Projetos.GetValueOrDefault(fluxo.ProjetoId)?.DaPropriaEsteira == true)
                return RollbackErros.ProjetoDaEsteira.Code;
            var doProjeto = contexto.FluxosDosProjetos.Where(f => f.ProjetoId == fluxo.ProjetoId).ToList();
            var recente = RegrasDoRollback.PodeReverterNoProjeto(fluxo, doProjeto);
            if (!recente.IsSuccess)
                return recente.Errors[0].Code;
            if (RegrasDoRollback.OutroFluxoPublicando(fluxo, doProjeto))
                return RollbackErros.ProducaoOcupada.Code;

            var alvo = RegrasDoRollback.EscolherAlvo(fluxo, doProjeto);
            if (!alvo.IsSuccess)
                return alvo.Errors[0].Code;

            return !acesso.EhMor && !RegrasDoRollback.ConferirContract(fluxo, alvo.Value, doProjeto).IsSuccess ? RegrasDoRollback.CodigoContractAplicado : null;
        }
    }
}
