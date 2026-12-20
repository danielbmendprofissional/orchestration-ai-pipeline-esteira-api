using Esteira.Domain.Aplicacoes;

namespace Esteira.Application.Aplicacoes
{
    // O que a pessoa logada tem sobre uma Aplicação: papéis vinculados e a role global `mor`.
    public sealed record AcessoAplicacao(bool EhMor, IReadOnlyList<PapelAplicacao> Papeis)
    {
        public bool TemPapel => Papeis.Count > 0;

        public bool Pode(OperacaoAplicacao operacao) => EhMor || operacao switch
        {
            OperacaoAplicacao.Ver => TemPapel,
            OperacaoAplicacao.EditarCadastro => Papeis.Contains(PapelAplicacao.Analista),
            OperacaoAplicacao.EditarPolitica => Papeis.Contains(PapelAplicacao.AprovadorTecnico),
            OperacaoAplicacao.AbrirReview => Papeis.Contains(PapelAplicacao.Membro) || Papeis.Contains(PapelAplicacao.AprovadorTecnico),
            OperacaoAplicacao.DecidirFatia => Papeis.Contains(PapelAplicacao.AprovadorTecnico),
            OperacaoAplicacao.AbrirEntrega => Papeis.Contains(PapelAplicacao.Membro),
            OperacaoAplicacao.PedirExcecao => TemPapel,
            OperacaoAplicacao.DecidirExcecao => Papeis.Contains(PapelAplicacao.AprovadorTecnico),
            OperacaoAplicacao.AceitarExcecaoEmLote => Papeis.Contains(PapelAplicacao.Publicador),
            OperacaoAplicacao.AprovarEtapa => Papeis.Contains(PapelAplicacao.AprovadorTecnico),
            OperacaoAplicacao.ConfirmarProducao => Papeis.Contains(PapelAplicacao.Publicador),
            OperacaoAplicacao.UsarAtalho => Papeis.Contains(PapelAplicacao.Publicador),
            OperacaoAplicacao.Substituir => Papeis.Contains(PapelAplicacao.Publicador),
            OperacaoAplicacao.CancelarFluxo or OperacaoAplicacao.ReverterProducao => Papeis.Contains(PapelAplicacao.Publicador),
            OperacaoAplicacao.Reexecutar => Papeis.Contains(PapelAplicacao.AprovadorTecnico),
            OperacaoAplicacao.ReexecutarProducao => Papeis.Contains(PapelAplicacao.Publicador),
            OperacaoAplicacao.AlterarTipoDaMudanca => Papeis.Contains(PapelAplicacao.Publicador),
            OperacaoAplicacao.ReaplicarRotulo => Papeis.Contains(PapelAplicacao.Publicador),
            OperacaoAplicacao.EditarNotas => Papeis.Contains(PapelAplicacao.Membro) || Papeis.Contains(PapelAplicacao.AprovadorTecnico),
            OperacaoAplicacao.LiberarFatia => Papeis.Contains(PapelAplicacao.AprovadorNegocio),
            OperacaoAplicacao.ExcluirFatia => Papeis.Contains(PapelAplicacao.AprovadorNegocio),
            OperacaoAplicacao.AlterarFlag => Papeis.Contains(PapelAplicacao.AprovadorNegocio) || Papeis.Contains(PapelAplicacao.Publicador),
            _ => false
        };
    }
}
