using Esteira.Application.Aplicacoes;
using Esteira.Domain.Entregas;

namespace Esteira.Application.Entregas.Aprovacoes
{
    // E4: PodeSubstituir (Fluxo na fila do hml, Publicador ou MOR) e PodeReexecutar (alguma Etapa falhou ou barrada no gate que a pessoa pode reexecutar).
    // Só valem com Features:E4 ligada; padrão false mantém o contrato da E3.
    public sealed record PermissoesDoFluxoDto(
        bool PodeAprovar, bool PodeReprovar, bool PodeConfirmarProducao, bool PodeUsarAtalho, bool SeraAutoaprovacao,
        bool PodeSubstituir = false, bool PodeReexecutar = false,
        bool? PodeAlterarTipo = null, bool? PodeReaplicarRotulo = null,
        // E7.6: só com Features:E7 (omitidos da resposta quando nulos).
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] bool? PodeLiberar = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] bool? PodeDesligar = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] bool? PodeReaplicar = null,
        // Excluir as Fatias não liberadas (Aprovador de negócio ou MOR); só com Features:E7.
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] bool? PodeExcluir = null,
        // E6.5: só com Features:E6 (omitidos quando nulos). `MotivoDeNaoPoder`: botão (`cancelar`, `reverter`, `voltarEntrega`) -> código do erro que a rota devolveria.
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] bool? PodeCancelar = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] bool? PodeReverter = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] bool? PodeVoltarEntrega = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyDictionary<string, string>? MotivoDeNaoPoder = null,
        // E6 review: `PodeDesvincular` (cancelar só este Fluxo e desvincular o outro) e `PodeCancelarEntrega` (cancelar a Entrega inteira); chaves `desvincular`/`cancelarEntrega` em MotivoDeNaoPoder.
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] bool? PodeDesvincular = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] bool? PodeCancelarEntrega = null,
        // Reexecutar a Liberação que falhou (Aprovador de negócio ou MOR); só com Features:E7.
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] bool? PodeReexecutarLiberacao = null,
        // Liberar depois: ligar de novo uma Fatia que ficou aguardando ou foi desligada (Aprovador de negócio ou MOR); só com Features:E7.
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] bool? PodeLiberarDepois = null);

    // Permissões do Fluxo na leitura da Entrega (spec 05). Mesmas regras das rotas de DecidirEtapaHandler: o papel vem de
    // AcessoAplicacao.Pode(operação), o estado é o que a transição do domínio exige e "quem abriu" só barra aprovar/confirmar
    // (não o MOR; reprovar não tem a restrição). Com Features:E3 desligada tudo é false.
    public static class PermissoesDoFluxo
    {
        public static PermissoesDoFluxoDto Calcular(
            FluxoEntity fluxo, AcessoAplicacao acesso, bool leitorAbriu, bool e3Ligada, bool e4Ligada = false, bool naFilaDoHml = false,
            bool leitorPediu = false, Func<EtapaFluxoEntity, bool>? reexecucaoRecusada = null)
        {
            var qa = fluxo.Etapa(EtapaDoFluxo.Qa);
            var hml = fluxo.Etapa(EtapaDoFluxo.Hml);
            var prd = fluxo.Etapa(EtapaDoFluxo.Prd);
            var podeSubstituir = e4Ligada && PodeSubstituir(fluxo, acesso, naFilaDoHml);
            var podeReexecutar = e4Ligada && new[] { qa, hml, prd }.Any(e => PodeReexecutar(fluxo, e, acesso, reexecucaoRecusada));

            // As rotas da E4 (Substituir, Reexecutar) não dependem da E3.
            if (!e3Ligada)
                return new PermissoesDoFluxoDto(false, false, false, false, false, podeSubstituir, podeReexecutar);

            var seraAutoaprovacao = acesso.EhMor && (leitorAbriu || leitorPediu);

            // Superado, cancelado ou revertido não aceita decisão humana (Substituir e Reexecutar já recusam por conta própria). O aviso de
            // autoaprovação continua valendo: liberar depois uma Fatia deste Fluxo ainda pede o motivo de quem abriu.
            if (!fluxo.Operavel)
                return new PermissoesDoFluxoDto(false, false, false, false, seraAutoaprovacao, podeSubstituir, podeReexecutar);

            var naoDecide = leitorAbriu && !acesso.EhMor;
            // E3c: quem pediu o hotfix também não aprova o QA nem o HML (a confirmação da produção segue só com "quem abriu").
            var naoAprova = (leitorAbriu || leitorPediu) && !acesso.EhMor;

            var algumaAguardando = qa.Estado == EstadoEtapa.AguardandoAprovacao || hml.Estado == EstadoEtapa.AguardandoAprovacao;
            var papelDeAprovar = acesso.Pode(OperacaoAplicacao.AprovarEtapa);
            var podeConfirmar = acesso.Pode(OperacaoAplicacao.ConfirmarProducao) && !naoDecide
                && prd.Estado == EstadoEtapa.AguardandoAprovacao && prd.ConfirmadaEm is null;
            // Basta sobrar o qa ou o hml por decidir; reprovado, não há atalho.
            var podeAtalho = acesso.Pode(OperacaoAplicacao.UsarAtalho) && (!Decidida(qa) || !Decidida(hml))
                && qa.Estado != EstadoEtapa.Reprovada && hml.Estado != EstadoEtapa.Reprovada;

            return new PermissoesDoFluxoDto(
                PodeAprovar: papelDeAprovar && algumaAguardando && !naoAprova,
                PodeReprovar: papelDeAprovar && algumaAguardando,
                PodeConfirmarProducao: podeConfirmar,
                PodeUsarAtalho: podeAtalho,
                SeraAutoaprovacao: seraAutoaprovacao,
                PodeSubstituir: podeSubstituir,
                PodeReexecutar: podeReexecutar);
        }

        // A operação que a rota Reexecutar exige para a Etapa: Aprovador técnico em qa/hml, Publicador na prd (MOR em todas).
        public static OperacaoAplicacao OperacaoDeReexecutar(EtapaDoFluxo etapa)
            => etapa == EtapaDoFluxo.Prd ? OperacaoAplicacao.ReexecutarProducao : OperacaoAplicacao.Reexecutar;

        // Mesma regra da rota Reexecutar (`RegrasDaReexecucao`): Etapa falhou, o papel certo e nada que a rota recusaria. Sem
        // `recusada` (quem não mostra o botão) vale só o que o Fluxo e a Etapa dizem.
        public static bool PodeReexecutar(
            FluxoEntity fluxo, EtapaFluxoEntity etapa, AcessoAplicacao acesso, Func<EtapaFluxoEntity, bool>? recusada = null)
            => etapa.PodeSerReexecutada && acesso.Pode(OperacaoDeReexecutar(etapa.Etapa))
                && !(recusada?.Invoke(etapa) ?? RegrasDaReexecucao.Recusa(fluxo, etapa, false, null, default, default));

        // Mesma regra da rota Substituir: Fluxo vivo na fila do hml e Publicador (ou MOR).
        public static bool PodeSubstituir(FluxoEntity fluxo, AcessoAplicacao acesso, bool naFilaDoHml)
            => fluxo.Operavel && naFilaDoHml && acesso.Pode(OperacaoAplicacao.Substituir);

        private static bool Decidida(EtapaFluxoEntity e) => e.Estado is EstadoEtapa.Concluido or EstadoEtapa.Reprovada;
    }
}
