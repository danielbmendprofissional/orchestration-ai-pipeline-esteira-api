using Esteira.Application.Aplicacoes;
using Esteira.Domain.Entregas;

namespace Esteira.Application.Entregas.Aprovacoes
{
    public sealed record PermissoesDoFluxoDto(
        bool PodeAprovar, bool PodeReprovar, bool PodeConfirmarProducao, bool PodeUsarAtalho, bool SeraAutoaprovacao);

    // Permissões do Fluxo na leitura da Entrega (spec 05). Mesmas regras das rotas de DecidirEtapaHandler: o papel vem de
    // AcessoAplicacao.Pode(operação), o estado é o que a transição do domínio exige e "quem abriu" só barra aprovar/confirmar
    // (não o MOR; reprovar não tem a restrição). Com Features:E3 desligada tudo é false.
    public static class PermissoesDoFluxo
    {
        public static PermissoesDoFluxoDto Calcular(FluxoEntity fluxo, AcessoAplicacao acesso, bool leitorAbriu, bool e3Ligada)
        {
            if (!e3Ligada)
                return new PermissoesDoFluxoDto(false, false, false, false, false);

            var qa = fluxo.Etapa(EtapaDoFluxo.Qa);
            var hml = fluxo.Etapa(EtapaDoFluxo.Hml);
            var prd = fluxo.Etapa(EtapaDoFluxo.Prd);
            var naoDecide = leitorAbriu && !acesso.EhMor;

            var algumaAguardando = qa.Estado == EstadoEtapa.AguardandoAprovacao || hml.Estado == EstadoEtapa.AguardandoAprovacao;
            var papelDeAprovar = acesso.Pode(OperacaoAplicacao.AprovarEtapa);
            var podeConfirmar = acesso.Pode(OperacaoAplicacao.ConfirmarProducao) && !naoDecide
                && prd.Estado == EstadoEtapa.AguardandoAprovacao && prd.ConfirmadaEm is null;
            var podeAtalho = acesso.Pode(OperacaoAplicacao.UsarAtalho) && !Decidida(qa) && !Decidida(hml);

            return new PermissoesDoFluxoDto(
                PodeAprovar: papelDeAprovar && algumaAguardando && !naoDecide,
                PodeReprovar: papelDeAprovar && algumaAguardando,
                PodeConfirmarProducao: podeConfirmar,
                PodeUsarAtalho: podeAtalho,
                SeraAutoaprovacao: acesso.EhMor && leitorAbriu);
        }

        private static bool Decidida(EtapaFluxoEntity e) => e.Estado is EstadoEtapa.Concluido or EstadoEtapa.Reprovada;
    }
}
