namespace Esteira.Application.Aplicacoes
{
    // Resposta de GET /aplicacoes/{id}/permissoes. PodeEditar = nome/sigla/ativa da Aplicação (MOR).
    public sealed record PermissoesAplicacao(bool PodeEditar, bool PodeEditarCadastro, bool PodeEditarPolitica, bool PodeGerenciarPapeis, bool PodeEditarTetoCusto,
        bool PodePedirExcecao, bool PodeDecidirExcecao, bool PodeAceitarExcecaoEmLote);

    // Resposta de GET /aplicacoes/permissoes. PodeVer (A1b) = MOR ou papel em ao menos uma Aplicação.
    public sealed record PermissoesGlobaisAplicacao(bool PodeCriar, bool PodeVer);
}
