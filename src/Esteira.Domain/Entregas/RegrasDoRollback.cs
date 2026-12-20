using Esteira.Domain.Common.Resultados;

namespace Esteira.Domain.Entregas
{
    public sealed record AlvoDoRollback(long FluxoId, string Sha);

    // E6 (spec 11, "Rollback é por Projeto"): o Rollback volta a produção de um Projeto ao Artefato anterior.
    public static class RegrasDoRollback
    {
        public const string CodigoSemVersaoAnterior = "rollback.sem-versao-anterior";
        public const string CodigoFluxoInvalido = "rollback.fluxo-invalido";

        // "Publicado" para Voltar a Entrega: Fluxo vivo, não revertido e com a prd `concluida` (a que falhou fica de fora). Usado pela rota e pela leitura.
        public static bool EhPublicadoParaVoltar(FluxoEntity fluxo)
            => fluxo.Vivo && !fluxo.Revertido && fluxo.Etapa(EtapaDoFluxo.Prd).Estado == EstadoEtapa.Concluido;

        // Voltar a Entrega: "mais de um Projeto em produção" (fora o da Esteira). Rota e leitura usam este predicado.
        public const int MinimoDePublicadosParaVoltar = 2;

        public static bool PodeVoltarEntrega(int publicadosForaDaEsteira) => publicadosForaDaEsteira >= MinimoDePublicadosParaVoltar;

        // Outro Fluxo vivo do Projeto está de fato publicando: prd `executando`, ou `aguardando-aprovacao` já confirmada (o bot ainda vai disparar).
        // Ocupação da produção parada (aguardando confirmação, prd falhou/bloqueada) não conta: não pode trancar a saída de emergência.
        public static bool OutroFluxoPublicando(FluxoEntity fluxo, IEnumerable<FluxoEntity> fluxosDoProjeto)
            => fluxosDoProjeto.Any(f => f.ProjetoId == fluxo.ProjetoId && f.Id != fluxo.Id && f.Vivo
                && f.Etapa(EtapaDoFluxo.Prd) is { Estado: EstadoEtapa.Executando } or { Estado: EstadoEtapa.AguardandoAprovacao, ConfirmadaEm: not null });

        // Ordem de publicação: quando a prd terminou (último evento aplicado a ela) e, no empate, o Id. É ela, não o Id do Fluxo, que diz qual é o
        // "mais recente" e qual é o "anterior" do Projeto (um Fluxo mais antigo pode publicar depois, ex.: Reexecutar ou fila).
        public static (DateTime PublicadoEm, long Id) ChaveDePublicacao(FluxoEntity fluxo)
            => (fluxo.Etapa(EtapaDoFluxo.Prd).UltimoEventoEm, fluxo.Id);

        // `a` foi publicado depois de `b`?
        private static bool Depois(FluxoEntity a, FluxoEntity b) => ChaveDePublicacao(a).CompareTo(ChaveDePublicacao(b)) > 0;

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

        // Só o Fluxo MAIS RECENTE do Projeto em produção (prd `concluida`, vivo, não revertido) pode ser revertido: com um posterior publicado,
        // o alvo e o banco já andaram. `fluxosDoProjeto` pode trazer qualquer Fluxo; o filtro é daqui.
        public static Result PodeReverterNoProjeto(FluxoEntity fluxo, IEnumerable<FluxoEntity> fluxosDoProjeto)
        {
            var pode = PodeReverter(fluxo);
            if (!pode.IsSuccess)
                return pode;

            return fluxosDoProjeto.Any(f => f.ProjetoId == fluxo.ProjetoId && f.Id != fluxo.Id && Depois(f, fluxo) && f.Vivo && !f.Revertido
                    && f.Etapa(EtapaDoFluxo.Prd).Estado == EstadoEtapa.Concluido)
                ? Result.Falha(new Erro(CodigoFluxoInvalido, "Só o Fluxo mais recente do Projeto em produção pode ser revertido.", TipoErro.Conflict))
                : Result.Sucesso();
        }

        // O alvo é o SHA do Fluxo mais recente do mesmo Projeto com a prd `concluida` e não revertido, anterior ao revertido (menor Id).
        // `fluxosDoProjeto` pode trazer qualquer Fluxo; o filtro é daqui. Sem alvo, 409 `rollback.sem-versao-anterior`.
        public static Result<AlvoDoRollback> EscolherAlvo(FluxoEntity revertido, IEnumerable<FluxoEntity> fluxosDoProjeto)
        {
            var pode = PodeReverter(revertido);
            if (!pode.IsSuccess)
                return Result<AlvoDoRollback>.Falha([.. pode.Errors]);

            var alvo = fluxosDoProjeto
                .Where(f => f.ProjetoId == revertido.ProjetoId && f.Id != revertido.Id && Depois(revertido, f) && f.Vivo && !f.Revertido && f.Sha is not null
                    && f.Etapa(EtapaDoFluxo.Prd).Estado == EstadoEtapa.Concluido)
                .OrderByDescending(f => ChaveDePublicacao(f))
                .FirstOrDefault();

            return alvo is null
                ? Result<AlvoDoRollback>.Falha(new Erro(CodigoSemVersaoAnterior, "Não há versão anterior em produção para voltar.", TipoErro.Conflict))
                : Result<AlvoDoRollback>.Sucesso(new AlvoDoRollback(alvo.Id, alvo.Sha!));
        }

        public const string CodigoContractAplicado = "rollback.contract-aplicado";
        public const string CodigoDependenteLigado = "rollback.dependente-ligado";

        // `contract` invalida o rollback: o banco não volta. Bloqueia se o Fluxo revertido, o alvo ou um Fluxo do Projeto publicado (prd concluida)
        // entre os dois tem Fatia ComContract. O mais recente é o citado (Fatia e Fluxo). Fluxo posterior ao revertido, de outro Projeto ou nunca publicado não conta.
        public static Result ConferirContract(FluxoEntity revertido, AlvoDoRollback alvo, IEnumerable<FluxoEntity> fluxosDoProjeto)
        {
            var alvoDaOrdem = fluxosDoProjeto.FirstOrDefault(f => f.Id == alvo.FluxoId) ?? revertido;
            var culpado = fluxosDoProjeto
                .Where(f => f.ProjetoId == revertido.ProjetoId && (f.Id == alvo.FluxoId || Depois(f, alvoDaOrdem)) && (f.Id == revertido.Id || Depois(revertido, f))
                    && (f.Id == revertido.Id || f.Id == alvo.FluxoId || f.Etapa(EtapaDoFluxo.Prd).Estado == EstadoEtapa.Concluido))
                .OrderByDescending(f => ChaveDePublicacao(f))
                .Select(f => (Fluxo: f, Fatia: f.Fatias.FirstOrDefault(x => x.ComContract)))
                .FirstOrDefault(x => x.Fatia is not null);

            return culpado.Fatia is null
                ? Result.Sucesso()
                : Result.Falha(new Erro(CodigoContractAplicado,
                    $"A Fatia {culpado.Fatia.CodigoFatia} do Fluxo {culpado.Fluxo.PublicId} aplicou uma migração contract: o rollback não devolve o banco.", TipoErro.Conflict));
        }

        // Trava inversa (a API não volta enquanto o front, na mesma Fatia, está ligado): cada Fatia com flag do Fluxo revertido que está ligada
        // em um Projeto que depende dele, e que não é revertido na mesma decisão, trava. "Voltar a Entrega" resolve pela ordem inversa.
        public static Result ConferirDependenteLigado(
            FluxoEntity revertido, IReadOnlySet<long> projetosRevertidosNaDecisao, IEnumerable<(long ProjetoId, long DependeDeProjetoId)> dependencias,
            Func<long, string, bool> flagLigadoNoProjeto, Func<long, string> nomeDoProjeto)
        {
            var arestas = dependencias.ToList();
            foreach (var fatia in revertido.Fatias.Where(f => f.ComFlag).OrderBy(f => f.CodigoFatia, StringComparer.Ordinal))
                foreach (var dependente in arestas.Where(a => a.DependeDeProjetoId == revertido.ProjetoId && !projetosRevertidosNaDecisao.Contains(a.ProjetoId))
                    .Select(a => a.ProjetoId).Distinct().OrderBy(p => p))
                    if (flagLigadoNoProjeto(dependente, fatia.CodigoFatia))
                        return Result.Falha(new Erro(CodigoDependenteLigado,
                            $"Desligue antes a Fatia {fatia.CodigoFatia} no Projeto {nomeDoProjeto(dependente)}: ele depende do Projeto {nomeDoProjeto(revertido.ProjetoId)}, que seria revertido.",
                            TipoErro.Conflict));

            return Result.Sucesso();
        }
    }
}
