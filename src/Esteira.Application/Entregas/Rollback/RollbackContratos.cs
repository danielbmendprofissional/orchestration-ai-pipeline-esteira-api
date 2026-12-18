using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;

namespace Esteira.Application.Entregas.Rollback
{
    // Quem pede (a pessoa da sessão) e a Aplicação. `EhMor`: só o MOR segue com `contract` aplicado.
    public sealed record ContextoDoRollback(long AplicacaoId, long PessoaId, string Sub, string Nome, bool EhMor);

    // E6.3 (spec 11): Rollback de produção por Projeto. Chamado DENTRO da transação de quem decide (o handler), nunca do controller.
    // Nada é gravado quando devolve falha: todas as recusas saem antes de qualquer escrita.
    public interface IRollbackDeProducao
    {
        Task<Result> PedirAsync(
            ContextoDoRollback contexto, FluxoEntity fluxo, string? motivo, bool ignorarContract, string? motivoContract, CancellationToken cancellationToken = default);

        // Voltar a Entrega: um Rollback por Fluxo publicado, em ordem inversa à dependência (o front antes da API); cada Ação espera a anterior `confirmada`.
        Task<Result> VoltarEntregaAsync(
            ContextoDoRollback contexto, EntregaEntity entrega, string? motivo, bool ignorarContract, string? motivoContract, CancellationToken cancellationToken = default);
    }

    // Escrita do RollbackDoProjeto (EsteiraContext; o SaveChanges é do IUnitOfWork) e a leitura dos Fluxos do Projeto que o alvo precisa.
    public interface IRollbackRepositorio
    {
        // A violação do índice único (um rollback não encerrado por Projeto) sobe no SaveChanges como ViolacaoDeUnicidadeException.
        Task AdicionarAsync(RollbackDoProjetoEntity rollback, CancellationToken cancellationToken = default);

        // Com rastreio: o rollback do Projeto ainda não encerrado (o Projeto está "em rollback"); nulo se não há.
        Task<RollbackDoProjetoEntity?> ObterAbertoDoProjetoAsync(long projetoId, CancellationToken cancellationToken = default);

        // Todos os Fluxos do Projeto, com Etapas e Fatias (base de EscolherAlvo e do `contract`).
        Task<IReadOnlyList<FluxoEntity>> ListarFluxosDoProjetoAsync(long projetoId, CancellationToken cancellationToken = default);
    }

    public static class RollbackErros
    {
        public static readonly Erro ProjetoEmRollback = new(
            "rollback.projeto-em-rollback", "O Projeto já está em rollback: espere a correção ser publicada.", TipoErro.Conflict);
        public static readonly Erro IgnorarContractSoMor = new(
            "rollback.ignorar-contract-so-mor", "Só o MOR pode seguir com o rollback apesar do `contract` aplicado.", TipoErro.Forbidden);
        public static readonly Erro EntregaSemFluxoPublicado = new(
            "rollback.entrega-sem-fluxo-publicado", "A Entrega não tem Fluxo publicado em produção para voltar.", TipoErro.Conflict);
        public static readonly Erro Conflito = new(
            "rollback.conflito", "Outra decisão aconteceu agora sobre este Projeto ou Fluxo; recarregue e tente de novo.", TipoErro.Conflict);
    }
}
