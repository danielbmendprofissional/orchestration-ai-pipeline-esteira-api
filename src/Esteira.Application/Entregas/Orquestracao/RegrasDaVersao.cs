using Esteira.Application.Aplicacoes;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;

namespace Esteira.Application.Entregas.Orquestracao
{
    // E4b.6: o predicado único das duas permissões da versão. As rotas (Alterar tipo, Reaplicar rótulo) e a leitura da Entrega
    // (podeAlterarTipo, podeReaplicarRotulo) chamam estas funções, para a tela nunca mostrar botão que a rota recusa.
    public static class RegrasDaVersao
    {
        // Alterar tipo: só com a Entrega aberta (o resto do travamento mora no Fluxo: Superado, número, prd confirmada).
        public static bool EntregaAberta(EntregaEntity entrega) => entrega.Situacao == SituacaoEntrega.Aberta;

        public static bool TipoEditavel(EntregaEntity entrega, FluxoEntity fluxo) => EntregaAberta(entrega) && !fluxo.TipoTravado;

        public static bool PodeAlterarTipo(EntregaEntity entrega, FluxoEntity fluxo, AcessoAplicacao acesso)
            => acesso.Pode(OperacaoAplicacao.AlterarTipoDaMudanca) && TipoEditavel(entrega, fluxo);

        // `ultimaAcao`: a Ação `rotular` mais recente do Fluxo (a tentativa atual). Estado do rótulo `falhou`, Fluxo vivo, número gravado e prd
        // concluída, e nenhuma Ação da tentativa atual ainda pedida/executando (trava de segundo clique). `agora`/`prazo` ficam na assinatura
        // por compatibilidade com quem chama.
        public static bool ReaplicacaoValida(FluxoEntity fluxo, AcaoBotEntity? ultimaAcao, DateTime agora, TimeSpan prazo)
        {
            if (fluxo.Superado || fluxo.Versao is null || fluxo.Etapa(EtapaDoFluxo.Prd).Estado != EstadoEtapa.Concluido)
                return false;
            if (EstadoDoRotulo.Calcular(fluxo, ultimaAcao, flagLigada: true) != EstadoRotulo.Falhou)
                return false;

            return !AcaoEmCurso(ultimaAcao);
        }

        public static bool PodeReaplicarRotulo(FluxoEntity fluxo, AcaoBotEntity? ultimaAcao, DateTime agora, TimeSpan prazo, AcessoAplicacao acesso)
            => acesso.Pode(OperacaoAplicacao.ReaplicarRotulo) && ReaplicacaoValida(fluxo, ultimaAcao, agora, prazo);

        // Só a Ação da tentativa atual ainda pedida/executando trava o segundo clique. Uma Ação confirmada (pipeline criada) não trava:
        // sem resultado o estado é `aplicando`, e com falha o webhook já gravou `falhou` (falha de tentativa antiga é ignorada lá).
        private static bool AcaoEmCurso(AcaoBotEntity? ultima)
            => ultima is { Estado: EstadoAcaoBot.Pedida or EstadoAcaoBot.Executando };
    }
}
