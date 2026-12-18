using Esteira.Domain.Common.Resultados;

namespace Esteira.Domain.Entregas
{
    public sealed record AlvoDoRollback(long FluxoId, string Sha);

    // E6 (spec 11, "Rollback é por Projeto"): o Rollback volta a produção de um Projeto ao Artefato anterior.
    public static class RegrasDoRollback
    {
        public const string CodigoSemVersaoAnterior = "rollback.sem-versao-anterior";
        public const string CodigoFluxoInvalido = "rollback.fluxo-invalido";

        // Só um Fluxo em produção pode ser revertido: prd `concluida` (versão publicada com problema) ou `falhou` (deploy pela metade),
        // vivo e ainda não revertido.
        public static Result PodeReverter(FluxoEntity fluxo)
        {
            var prd = fluxo.Etapa(EtapaDoFluxo.Prd).Estado;
            if (!fluxo.Vivo || fluxo.Revertido || prd is not (EstadoEtapa.Concluido or EstadoEtapa.Falhou))
                return Result.Falha(new Erro(CodigoFluxoInvalido,
                    "Só um Fluxo em produção (prd concluída ou que falhou) e ainda não revertido pode ser revertido.", TipoErro.Conflict));

            return Result.Sucesso();
        }

        // O alvo é o SHA do Fluxo mais recente do mesmo Projeto com a prd `concluida` e não revertido, anterior ao revertido (menor Id).
        // `fluxosDoProjeto` pode trazer qualquer Fluxo; o filtro é daqui. Sem alvo, 409 `rollback.sem-versao-anterior`.
        public static Result<AlvoDoRollback> EscolherAlvo(FluxoEntity revertido, IEnumerable<FluxoEntity> fluxosDoProjeto)
        {
            var pode = PodeReverter(revertido);
            if (!pode.IsSuccess)
                return Result<AlvoDoRollback>.Falha([.. pode.Errors]);

            var alvo = fluxosDoProjeto
                .Where(f => f.ProjetoId == revertido.ProjetoId && f.Id < revertido.Id && f.Vivo && !f.Revertido && f.Sha is not null
                    && f.Etapa(EtapaDoFluxo.Prd).Estado == EstadoEtapa.Concluido)
                .OrderByDescending(f => f.Id)
                .FirstOrDefault();

            return alvo is null
                ? Result<AlvoDoRollback>.Falha(new Erro(CodigoSemVersaoAnterior, "Não há versão anterior em produção para voltar.", TipoErro.Conflict))
                : Result<AlvoDoRollback>.Sucesso(new AlvoDoRollback(alvo.Id, alvo.Sha!));
        }
    }
}
