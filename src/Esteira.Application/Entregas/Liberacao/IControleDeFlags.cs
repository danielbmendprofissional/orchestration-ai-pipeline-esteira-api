using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;

namespace Esteira.Application.Entregas.Liberacao
{
    // Quem decide: a Aplicação da Entrega, a Pessoa (Id interno), o sub/nome da sessão e se é MOR.
    public sealed record ContextoDaLiberacao(long AplicacaoId, long PessoaId, string Sub, string Nome, bool EhMor, string? MotivoAutoaprovacao = null,
        IReadOnlyList<ProjetoRetido>? Retidos = null, Guid? SoNoProjeto = null);

    // ADR-0029: o front que não liga nesta decisão (a Fatia fica "Liberada em parte").
    public sealed record ProjetoRetido(string Fatia, Guid ProjetoId);

    // E7 (spec 09-liberacao-e-flags.md, "Backend"): controle do flag de produção. Chamado dentro da transação de quem decide, nunca do
    // controller. Desligar, reaplicar e o fim da pipeline entram nas tickets seguintes.
    public interface IControleDeFlags
    {
        // Chamado por AoConcluirProducaoAsync: cria a Liberação da Fatia (`aguardando` ou, sem flag, `liberada`) quando todos os Fluxos
        // vivos da Fatia na Entrega têm a prd concluida. Idempotente. Não grava (quem chama confirma a transação).
        Task<Result> AoPublicarFatiaAsync(FluxoEntity fluxo, CancellationToken cancellationToken = default);

        // E7.2: a decisão da Liberação (uma vez por Entrega publicada). `fatias` pode ser vazia (concluir sem liberar nada). Dentro da
        // transação de quem chama, que confirma. Falha = nada a gravar (quem chama desfaz).
        Task<Result> DecidirLiberacaoAsync(EntregaEntity entrega, IReadOnlyList<string> fatias, ContextoDaLiberacao contexto, CancellationToken cancellationToken = default);

        // E7.3: o fim da pipeline `liberacao` da Ação (webhook, T1). success: flags aplicados, Fatias liberadas quando todos os Projetos aplicaram,
        // Ação do Projeto dependente pedida ao consumer e Entrega encerrada quando nenhuma selecionada resta liberando. failed/canceled: flags
        // falhou (Ligado segue true), Fatias falha-ao-liberar, Ações dependentes canceladas; nada é restaurado. Só muda as entidades (e publica as
        // Ações no outbox): quem chama confirma/falha a Ação e grava tudo num SaveChanges. Idempotente. Ação que não é Liberar: no-op (E7.4).
        Task<Result> AoFimDaPipelineAsync(AcaoBotEntity acao, bool sucesso, CancellationToken cancellationToken = default);

        // E7.3: Reexecutar a Liberação da Fatia em falha-ao-liberar: nova Ação Liberar (tentativa +1) por Projeto que ainda não aplicou, a Fatia
        // volta a liberando. Dentro da transação de quem chama. Fatia em outro estado: 409 liberacao.reexecucao-invalida.
        Task<Result> ReexecutarLiberacaoAsync(EntregaEntity entrega, string codigoFatia, ContextoDaLiberacao contexto, CancellationToken cancellationToken = default);

        // E7.4: Desligar o flag da Fatia (liberada ou falha-ao-liberar): Ligado=false e aplicando nos Projetos da Fatia, Fatia volta a aguardando,
        // Ação AplicarFlags por Projeto (o dependente primeiro). Confere a trava inversa. Dentro da transação de quem chama.
        Task<Result> DesligarAsync(string codigoFatia, string? motivo, ContextoDaLiberacao contexto, CancellationToken cancellationToken = default);

        // E7.4: Reaplicar o estado atual do banco (Ligado não muda): Ação AplicarFlags por Projeto; Fatia em falha-ao-liberar reexecuta a Liberar.
        Task<Result> ReaplicarAsync(string codigoFatia, ContextoDaLiberacao contexto, CancellationToken cancellationToken = default);

        // E7b.2: Liberar depois (sem smoke nem ZAP) uma Fatia aguardando com flag: flags ligados e aplicando por Projeto, Fatia liberando com
        // LiberadaDepois, Ação AplicarFlags por Projeto (nunca Liberar). Fatia só do Projeto da própria Esteira fica liberada na chamada.
        Task<Result> LiberarDepoisAsync(string codigoFatia, ContextoDaLiberacao contexto, CancellationToken cancellationToken = default);

        // E7b.4: Excluir a Fatia aguardando com flag (motivo de 10 a 2000): excluida, sem mexer em FlagDoAmbiente. Dentro da transação de quem chama.
        Task<Result> ExcluirAsync(string codigoFatia, string? motivo, ContextoDaLiberacao contexto, CancellationToken cancellationToken = default);

        // E8.2: Excluir a Fatia Pronta para Entrega (sem LiberacaoDaFatia): grava a FatiaExcluida (SemFlag lido da spec por quem chama) e audita,
        // sem mexer em FlagDoAmbiente. Papel, releitura do GitLab, flag conhecido e "fora de Entrega aberta" são de IFatiaProntaParaExcluir.
        // Dentro da transação de quem chama.
        Task<Result> ExcluirProntaAsync(string codigoFatia, bool semFlag, string? motivo, ContextoDaLiberacao contexto, CancellationToken cancellationToken = default);
    }
}
