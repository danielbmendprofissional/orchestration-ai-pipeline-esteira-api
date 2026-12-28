using Esteira.Application.Interfaces.Integracoes;

namespace Esteira.Application.Fatias
{
    // Leitura do Painel (P1.4): tipos puros, sem I/O. Os leitores são tolerantes e nunca lançam por formato quebrado.

    // Repositório de código da Fatia (coluna `Repositório` do mapa); `infra`/`template` não entram.
    public enum RepositorioFatia { Api, Frontend }

    // E7b: os três últimos nascem da sobreposição da `LiberacaoDaFatia` do banco (nunca do GitLab) e só existem com `Features:E7b`.
    public enum EstadoDaFatia { Planejada, ComSpec, EmExecucao, EmRevisao, ProntaParaEntrega, AguardandoLiberacao, Liberada, Excluida }

    // Uma linha da tabela "Mapa de fatias". `Status` guarda o texto como está; `StatusReconhecido` = `feito` ou `—`.
    // `CaminhoSpec` é o caminho no repositório do workspace (`specs/feature/...`); `IssueMae` é o `#n` do mapa.
    public sealed record LinhaDoMapa(
        string Codigo, string Titulo, string Status, bool StatusReconhecido, bool Feito,
        string? CaminhoSpec, long? IssueMae, IReadOnlyList<RepositorioFatia> Repositorios,
        string RepositorioTexto, bool FormatoAnterior,
        IReadOnlyList<string>? DependeDeOpcional = null, string? LimpezaDe = null)
    {
        // Coluna "Depende de" (E1a): só os códigos de Fatia; vazia no formato anterior.
        public IReadOnlyList<string> DependeDe => DependeDeOpcional ?? [];
    }

    // Cabeçalho da spec. `Flag` ausente conta como sim (contrato); `FormatoAnterior` = falta `risco:`, `flag:` ou `base:`.
    public sealed record CabecalhoDaSpec(string? Titulo, string? Risco, bool Flag, string? Base, bool FormatoAnterior, bool Contract = false);

    // `<código> — <título>` ou `<código>.<N> — <título>` (filha, `NumeroTask` preenchido).
    public sealed record TituloDeFatia(string Codigo, int? NumeroTask, string Titulo);

    public sealed record TaskDoBloco(
        string Codigo, int NumeroTask, long IssueFilha, bool Feita, string? Sha, bool EmAndamento,
        string? Executor, bool ReviewPass);

    // Bloco `<!-- execucao -->` da issue-mãe. `SuiteCompleta`/`Review`/`Mr`: estado do `[x]`/`[ ]`.
    public sealed record BlocoDeExecucao(
        string? Area, string? Modo, string? Inicio, IReadOnlyList<TaskDoBloco> Tasks,
        bool SuiteCompleta, bool Review, bool Mr)
    {
        public int TasksFeitas => Tasks.Count(t => t.Feita);

        // "N de M tasks"; null se o bloco não tem task.
        public string? Progresso => Tasks.Count == 0 ? null : $"{TasksFeitas} de {Tasks.Count} tasks";
    }

    // Branch `feature/<fatia minúscula>-<slug>`.
    public sealed record BranchDeFatia(string Codigo, string Slug);

    // Commit `<tipo>: <o que fez> (<fatia>.<N> · workspace#<filha>)` + trailer `Executed-by`.
    public sealed record CommitDeTask(string Tipo, string Descricao, string Codigo, int NumeroTask, long IssueFilha, string? Executor);

    // MR lida de um repositório de código da Fatia.
    public sealed record MrDaFatia(RepositorioFatia Repositorio, MergeRequestGitLabDto Mr);

    // `Progresso`: "N de M tasks" (Em execução) ou "CI verde, aguardando você" / "CI vermelho" / "CI rodando" /
    // "em correção" (Em revisão); null quando não há o que dizer. `FormatoAnterior`: peça faltando (ex.: mãe em execução sem bloco).
    public sealed record ResultadoDeEstado(EstadoDaFatia Estado, string? Progresso, bool EmCorrecao, bool FormatoAnterior);

    // E1a: `Flag` = `flag:` da spec (ausente = sim); `FlagConhecido` = false quando o mapa aponta uma spec que não pôde ser lida (Flag vale sim, mas não é confiável); `DependeDe` = coluna do mapa; `LimpezaDe` = Fatia que a linha `<código>-L` limpa.
    // Uma Fatia do Painel. `IssueMae` = `Iid` da mãe resolvida; `Risco` vem da spec (null se spec ilegível ou ausente).
    public sealed record FatiaLida(
        string Codigo, string Titulo, string Status, bool StatusReconhecido,
        IReadOnlyList<RepositorioFatia> Repositorios, string? Risco, bool SpecDisponivel, string? CaminhoSpec,
        long? IssueMae, ResultadoDeEstado Estado, bool FormatoAnterior, DetalheDaFatia? Detalhe = null,
        bool Flag = true, IReadOnlyList<string>? DependeDe = null, string? LimpezaDe = null, bool FlagConhecido = true, bool Contract = false, string? Aviso = null);

    // Filha da mãe (`<código>.<N> — …`); `Repositorio` vem da label `backend`/`frontend` (null se não diz).
    public sealed record FilhaDaFatia(long Iid, int NumeroTask, string Titulo, string Estado, RepositorioFatia? Repositorio);

    // Task do bloco de execução. `Repositorio`: o da filha (label), senão o único da Fatia, senão null.
    public sealed record TaskDaGaveta(
        string Codigo, int NumeroTask, long IssueFilha, bool Feita, bool EmAndamento, string? Sha,
        string? Executor, bool ReviewPass, RepositorioFatia? Repositorio);

    // MR da Fatia num repositório (casada pelo título `<código> — …`).
    public sealed record MrDaGaveta(RepositorioFatia Repositorio, long Iid, string Titulo, string Estado, string Branch, string? StatusPipeline);

    // O que a gaveta mostra e a linha da lista não: guardado no mesmo instantâneo (sem segunda leitura).
    public sealed record DetalheDaFatia(
        string? MaeTitulo, string? MaeEstado,
        IReadOnlyList<FilhaDaFatia> Filhas, IReadOnlyList<TaskDaGaveta> Tasks, IReadOnlyList<MrDaGaveta> Mrs);
}
