using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;

namespace Esteira.Application.Entregas.Orquestracao
{
    // Quem decide (a Aplicação da Entrega e a pessoa que pediu): vai na Ação do bot e na auditoria.
    // `Origem` é a da auditoria: sem sessão (webhook, esteira-abrir, reconciliador) o autor é o ator fixo da origem, nunca o usuário atual.
    // `SomenteDoFluxo` (reconciliador, webhook e o próprio orquestrador): `AoLiberarAsync` só solta se o ocupante ainda for esse Fluxo; senão `ambiente.ocupado`, sem mudar nada.
    public sealed record ContextoDaOrquestracao(long AplicacaoId, long PessoaId, OrigemAuditoria Origem = OrigemAuditoria.Tela)
    {
        public long? SomenteDoFluxo { get; init; }
    }

    // E4.3 (spec 06): reserva da ocupação, fila FIFO e Ações `promover`/`disparar-fluxo`. Serviço de aplicação chamado DENTRO da
    // transação de quem decide (aprovar, confirmar, Atalho, Substituir), nunca do controller. Com Features:E4 desligada é inerte.
    public interface IOrquestradorDoFluxo
    {
        // Features:E4 ligada. Quem decide só abre a transação da orquestração quando for true.
        bool Ativo { get; }

        // `qa` aprovado: reserva o hml e pede `promover`, ou entra na fila do hml se ocupado. Outra Etapa/estado: nada.
        Task<Result> AoAprovarAsync(ContextoDaOrquestracao contexto, FluxoEntity fluxo, EtapaFluxoEntity etapa, CancellationToken cancellationToken = default);

        // Produção confirmada: reserva a produção (libera o hml do Fluxo e promove a fila do hml) e pede `promover`,
        // ou `disparar-fluxo` em production quando qa e hml foram puladas (Atalho). Ocupada: entra na fila da produção.
        Task<Result> AoConfirmarProducaoAsync(ContextoDaOrquestracao contexto, FluxoEntity fluxo, CancellationToken cancellationToken = default);

        // Libera a ocupação do Projeto×Ambiente e promove o primeiro da fila (reserva + Ação). Fila vazia: só libera.
        Task<Result> AoLiberarAsync(ContextoDaOrquestracao contexto, long projetoId, AmbienteDeploy ambiente, CancellationToken cancellationToken = default);

        // E4b.4 (critério 8): a Etapa prd do Fluxo ficou `concluido`: grava a Ação `rotular` (outbox) quando o Fluxo tem número e ainda não foi
        // rotulado. Idempotente pela chave (tentativa de rótulo). Inerte sem Features:E4/E4b, no Projeto da própria Esteira e no Fluxo Superado.
        // Chamado DENTRO da transação que libera a produção.
        // `exigirPedido` (Reaplicar): quando nada seria pedido (inerte, Superado, já rotulado, chave existente) devolve `rotulo.reaplicacao-invalida` em vez de sucesso.
        Task<Result> AoConcluirProducaoAsync(ContextoDaOrquestracao contexto, long fluxoId, CancellationToken cancellationToken = default, bool exigirPedido = false);

        // O hml do Fluxo ficou reprovada/pulada (reprovar, Atalho): solta o que ele ocupa ou espera no hml e promove a fila.
        Task<Result> AoSairDoHmlAsync(ContextoDaOrquestracao contexto, FluxoEntity fluxo, CancellationToken cancellationToken = default);

        // E4.7 (critério 25): o Atalho pulou o qa enquanto a pipeline dele ainda rodava (a Etapa estava `executando` com PipelineGitLabId):
        // grava a Ação `cancelar-pipeline` (qa) para ela. O SHA do Fluxo não muda: o Atalho só publica o gravado na abertura.
        Task<Result> AoPularQaEmExecucaoAsync(ContextoDaOrquestracao contexto, FluxoEntity fluxo, CancellationToken cancellationToken = default);

        // Atalho que pula só o hml com o deploy dele rodando: cancela a pipeline.
        Task<Result> AoPularHmlEmExecucaoAsync(ContextoDaOrquestracao contexto, FluxoEntity fluxo, CancellationToken cancellationToken = default);

        // E4.4 (critério 11): o `esteira-abrir` do qa registrou o Artefato do `novoFluxo`: os Fluxos mais velhos do Projeto com o qa não aprovado
        // ficam Superados (cancelar-pipeline + tag), soltam ocupação/fila, e a Entrega encerra quando todos os Fluxos dela estão Superados.
        Task<Result> AoSuperarAsync(ContextoDaOrquestracao contexto, FluxoEntity novoFluxo, CancellationToken cancellationToken = default);

        // Substituir (hml): o Fluxo precisa estar na fila do hml; o ocupante vira Superado e este Fluxo entra.
        Task<Result> SubstituirAsync(ContextoDaOrquestracao contexto, FluxoEntity fluxo, CancellationToken cancellationToken = default);

        // E4.5 (critério 15): a Etapa falhou volta a disparar. Sobe a tentativa da Etapa e grava a Ação `reexecutar` (outbox) com a ocupação
        // do Ambiente mantida (nada é liberado nem reservado). Etapa em outro estado, Fluxo Superado ou Features:E4 desligada: etapa.reexecucao-invalida.
        // E4.8 (critério 27): com Artefato registrado (Sha) reaproveita a imagem (processo `promocao`); sem ele, ou com `reconstruir`, reconstrói
        // (processo `fluxo`). No qa o reaproveitamento exige `Orquestracao:ReaproveitarArtefatoNoQa`. A escolha vai na Ação e na auditoria.
        Task<Result> ReexecutarAsync(ContextoDaOrquestracao contexto, FluxoEntity fluxo, EtapaFluxoEntity etapa, CancellationToken cancellationToken = default, bool reconstruir = false);

        // E6.2 (Cancelamento): o Fluxo foi cancelado. Pede a Ação `cancelar-pipeline` (pipeline em curso e, no executor, a tag `fluxo/<id>`), tira o Fluxo
        // das filas e libera o que ele ocupa no hml e na produção, promovendo o primeiro de cada fila. Inerte sem Features:E4 e no Projeto da própria Esteira.
        Task<Result> AoCancelarAsync(ContextoDaOrquestracao contexto, FluxoEntity fluxo, CancellationToken cancellationToken = default);
    }

    public static class OrquestracaoErros
    {
        public static readonly Erro NaoEstaNaFila = new("fluxo.nao-esta-na-fila", "O Fluxo não está na fila do hml.", TipoErro.Conflict);
        // Fluxo Superado nunca volta: nenhuma decisão humana (aprovar, reprovar, confirmar produção, Atalho) vale mais.
        public static readonly Erro FluxoSuperado = new("fluxo.superado", "O Fluxo foi Superado por outro mais novo; não aceita mais decisões.", TipoErro.Conflict);
        public static readonly Erro FluxoCancelado = new("fluxo.cancelado", "O Fluxo foi cancelado; não aceita mais decisões.", TipoErro.Conflict);
        public static readonly Erro FluxoRevertido = new("fluxo.revertido", "O Fluxo foi revertido (rollback); não aceita mais decisões.", TipoErro.Conflict);

        // E6.5: por que o Fluxo não aceita decisão humana (Superado, cancelado ou revertido); nulo se aceita.
        public static Erro? RecusaDecisao(FluxoEntity fluxo)
            => fluxo.Superado ? FluxoSuperado : fluxo.Cancelado ? FluxoCancelado : fluxo.Revertido ? FluxoRevertido : null;

        public static readonly Erro ReexecucaoInvalida = new("etapa.reexecucao-invalida", "Só uma Etapa que falhou pode ser reexecutada.", TipoErro.Conflict);
        // E4b.2: dois Fluxos do Projeto disputaram o mesmo número X.Y.Z; o índice único (ProjetoId, Versao) decide e o perdedor tenta de novo.
        public static readonly Erro RotuloReaplicacaoInvalida = new("rotulo.reaplicacao-invalida", "Só um rótulo que falhou pode ser reaplicado.", TipoErro.Conflict);
        public const string IndiceDeVersao = "IX_Fluxo_ProjetoId_Versao";
        public static readonly Erro ConflitoDeGravacao = new("pipeline.conflito-de-gravacao", "Outra gravação concorrente no mesmo Fluxo; tente de novo.", TipoErro.Conflict);
    }
}
