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

        // `ultimaAcao`: a Ação `rotular` mais recente do Fluxo (a tentativa atual). Estado do rótulo `falhou`, número gravado e prd concluída,
        // e nenhuma trava de segundo clique: a Ação da tentativa atual ainda pedida/executando, ou confirmada dentro do prazo enquanto a
        // única falha registrada é anterior a ela (webhook atrasado da pipeline antiga).
        public static bool ReaplicacaoValida(FluxoEntity fluxo, AcaoBotEntity? ultimaAcao, DateTime agora, TimeSpan prazo)
        {
            if (fluxo.Superado || fluxo.Versao is null || fluxo.Etapa(EtapaDoFluxo.Prd).Estado != EstadoEtapa.Concluido)
                return false;
            if (EstadoDoRotulo.Calcular(fluxo, ultimaAcao, flagLigada: true) != EstadoRotulo.Falhou)
                return false;

            return !AcaoEmCurso(fluxo, ultimaAcao, agora, prazo);
        }

        public static bool PodeReaplicarRotulo(FluxoEntity fluxo, AcaoBotEntity? ultimaAcao, DateTime agora, TimeSpan prazo, AcessoAplicacao acesso)
            => acesso.Pode(OperacaoAplicacao.ReaplicarRotulo) && ReaplicacaoValida(fluxo, ultimaAcao, agora, prazo);

        private static bool AcaoEmCurso(FluxoEntity fluxo, AcaoBotEntity? ultima, DateTime agora, TimeSpan prazo)
        {
            if (ultima is null)
                return false;

            return ultima.Estado is EstadoAcaoBot.Pedida or EstadoAcaoBot.Executando
                || ultima is { Estado: EstadoAcaoBot.Confirmada } && fluxo.RotuloFalhouEm is { } falhou && falhou <= ultima.AtualizadaEm
                    && agora - ultima.AtualizadaEm < prazo;
        }
    }
}
