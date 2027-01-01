using Esteira.Application.Aplicacoes;
using Esteira.Domain.Entregas;

namespace Esteira.Application.Entregas.Liberacao
{
    // E7.6: os predicados das permissões da leitura da Entrega, com as mesmas condições que as rotas da Liberação conferem (papel, estado da
    // Entrega, estado da Fatia e do flag). A trava inversa de dependência (Desligar) fica na rota: depende do cadastro de dependências.
    public static class RegrasDaLiberacao
    {
        // Liberar: Aprovador de negócio ou MOR, Entrega publicada e ainda não decidida; quem abriu o Fluxo não libera, exceto o MOR (autoaprovação).
        public static bool PodeLiberar(FluxoEntity fluxo, EstadoDaEntrega estado, AcessoAplicacao acesso, bool leitorAbriu)
            => fluxo.Operavel && acesso.Pode(OperacaoAplicacao.LiberarFatia)
                && estado.Estado == EstadoEntrega.PublicadaAguardandoLiberacao && (!leitorAbriu || acesso.EhMor);

        // Liberar depois (ligar a Fatia de novo): decisão da Liberação já tomada e alguma Fatia com flag do Fluxo aguardando ou liberada em parte,
        // sem pipeline aplicando; quem abriu não libera, exceto o MOR. As mesmas condições de LiberarDepoisAsync.
        public static bool PodeLiberarDepois(
            FluxoEntity fluxo, bool decidida, AcessoAplicacao acesso, bool leitorAbriu,
            IReadOnlyList<LiberacaoDaFatiaEntity> liberacoes, IReadOnlyList<FlagDoAmbienteEntity> flags)
            => fluxo.Operavel && decidida && acesso.Pode(OperacaoAplicacao.LiberarFatia) && (!leitorAbriu || acesso.EhMor)
                && FatiasComFlag(fluxo, liberacoes).Any(l => l.PodeLiberarDepois().IsSuccess
                    && (Linha(fluxo, l, flags) is not { } linha || linha.PodeComandar().IsSuccess));

        // Reexecutar a Liberação: o mesmo papel de liberar, com alguma Fatia com flag do Fluxo em falha-ao-liberar.
        public static bool PodeReexecutar(FluxoEntity fluxo, AcessoAplicacao acesso, IReadOnlyList<LiberacaoDaFatiaEntity> liberacoes)
            => fluxo.Operavel && acesso.Pode(OperacaoAplicacao.LiberarFatia)
                && FatiasComFlag(fluxo, liberacoes).Any(l => l.Estado == EstadoLiberacao.FalhaAoLiberar);

        // Desligar: alguma Fatia com flag do Fluxo liberada ou em falha-ao-liberar, com a linha de flag ligada e sem pipeline aplicando.
        public static bool PodeDesligar(
            FluxoEntity fluxo, AcessoAplicacao acesso, IReadOnlyList<LiberacaoDaFatiaEntity> liberacoes, IReadOnlyList<FlagDoAmbienteEntity> flags)
            => fluxo.Operavel && acesso.Pode(OperacaoAplicacao.AlterarFlag)
                && FatiasComFlag(fluxo, liberacoes).Any(l => l.PodeDesligar().IsSuccess && Linha(fluxo, l, flags) is { Ligado: true } linha && linha.PodeComandar().IsSuccess);

        // Reaplicar: alguma Fatia com flag do Fluxo em falha-ao-liberar (reexecuta a Liberação) ou com linha de flag sem pipeline aplicando.
        public static bool PodeReaplicar(
            FluxoEntity fluxo, AcessoAplicacao acesso, IReadOnlyList<LiberacaoDaFatiaEntity> liberacoes, IReadOnlyList<FlagDoAmbienteEntity> flags)
            => fluxo.Operavel && acesso.Pode(OperacaoAplicacao.AlterarFlag)
                && FatiasComFlag(fluxo, liberacoes).Any(l => l.Estado == EstadoLiberacao.FalhaAoLiberar
                    || (Linha(fluxo, l, flags) is { } linha && linha.PodeComandar().IsSuccess));

        private static IEnumerable<LiberacaoDaFatiaEntity> FatiasComFlag(FluxoEntity fluxo, IReadOnlyList<LiberacaoDaFatiaEntity> liberacoes)
            => liberacoes.Where(l => !l.SemFlag && fluxo.Fatias.Any(f => f.ComFlag && f.CodigoFatia.Equals(l.CodigoFatia, StringComparison.OrdinalIgnoreCase)));

        private static FlagDoAmbienteEntity? Linha(FluxoEntity fluxo, LiberacaoDaFatiaEntity liberacao, IReadOnlyList<FlagDoAmbienteEntity> flags)
            => flags.FirstOrDefault(f => f.ProjetoId == fluxo.ProjetoId && f.CodigoFatia == liberacao.CodigoFatia);
    }
}
