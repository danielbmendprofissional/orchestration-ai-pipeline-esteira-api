using Esteira.Domain.Common.Resultados;

namespace Esteira.Application.Interfaces.Integracoes
{
    public sealed record GrupoGitLabDto(long Id, string Caminho, string Nome);

    // BranchPadrao: `default_branch` do projeto (null em repositório vazio ou quando o GitLab não informa).
    public sealed record ProjetoGitLabDto(long Id, string Caminho, string Nome, string? BranchPadrao = null);

    // Leitura do Painel (P1). Textos de terceiros chegam cortados: título em 200 caracteres, descrição em 2000.
    // Estado como o GitLab devolve: opened | closed (issue); opened | closed | merged | locked (MR).
    // Descricao: só vem preenchida nas issues com label `em-execucao` (a mãe, com o bloco de execução), cortada em 10000 caracteres.
    public sealed record IssueGitLabDto(long Iid, string Titulo, string Estado, IReadOnlyList<string> Labels, string? Descricao = null);

    // StatusPipeline: status do pipeline da MR (`head_pipeline`: success, failed, running, pending...); null se não há.
    public sealed record MergeRequestGitLabDto(
        long Iid, string Titulo, string Estado, string BranchOrigem, string? Descricao, string? StatusPipeline);

    // Caminho com namespace; PertenceAoGrupo = o caminho começa com `<grupoCaminho>/`.
    public sealed record ProjetoDoGrupoGitLabDto(long Id, string Caminho, string Nome, string? BranchPadrao, bool PertenceAoGrupo);

    // Leitura de uma MR por iid para a Ação do bot (P2b): Estado como o GitLab devolve (opened | closed | merged | locked),
    // BranchOrigem = source_branch, ShaCabeca = sha da cabeça, StatusPipeline = `head_pipeline.status` (null se não há).
    public sealed record MergeRequestDaAcaoGitLabDto(
        long Iid, string Estado, string BranchOrigem, string? ShaCabeca, string? StatusPipeline, string? ShaDoMerge = null);

    // Trigger token do Projeto criado na hora pelo executor: Id para apagar depois, Token para disparar a pipeline.
    // O Token nunca é logado nem guardado em banco.
    public sealed record TriggerTokenGitLabDto(long Id, string Token);

    // Status de uma pipeline por id (`success`, `failed`, `running`, `pending`...).
    public sealed record PipelineGitLabDto(long Id, string Status);

    // Trigger token existente no Projeto (usado pela limpeza dos tokens `esteira-acao-*` com mais de uma hora).
    // O valor do token NÃO vem nesta listagem e nunca é logado.
    public sealed record TriggerTokenListadoGitLabDto(long Id, string Description, DateTimeOffset CreatedAt);

    // Porta do GitLab (leitura A1; escrita só como Ação do bot, ADR-0010). O token do bot é por grupo
    // (`GitLab:Bots:<caminho-do-grupo>:Token`), por isso toda chamada leva o caminho do grupo raiz da Aplicação.
    // Erros (leitura): gitlab.bot-nao-configurado, gitlab.grupo-nao-encontrado, gitlab.indisponivel.
    // Erros (escrita, alinhados à tabela de `CodigoErro` da spec 03-acoes-do-bot-na-mr.md): gitlab.bot-nao-configurado
    // (token ausente ou BaseAddress), gitlab.sem-permissao (401/403), gitlab.mr-nao-encontrada (404 numa MR),
    // gitlab.merge-recusado (409/406/405 no merge), gitlab.indisponivel (rede, timeout, 5xx, 429 e os 4xx de
    // token/pipeline sem código próprio — ver Suposições da P2b.1). Nenhum token vai para erro nem log.
    public interface IGitLab
    {
        Task<Result<GrupoGitLabDto>> ObterGrupoAsync(string caminho, CancellationToken cancellationToken = default);

        Task<Result<IReadOnlyList<ProjetoGitLabDto>>> ListarProjetosDoGrupoAsync(string grupoCaminho, long grupoId, CancellationToken cancellationToken = default);

        // Sucesso com null = o arquivo não existe nessa ref.
        Task<Result<string?>> ObterArquivoAsync(string grupoCaminho, long projetoId, string caminho, string referencia, CancellationToken cancellationToken = default);

        // O mesmo, num repositório dado pelo caminho (o de deploy não é um Projeto da Aplicação).
        Task<Result<string?>> ObterArquivoDoRepositorioAsync(
            string grupoCaminho, string repositorio, string caminho, string referencia, CancellationToken cancellationToken = default);

        // SHA do commit da tag; sucesso com null = a tag não existe.
        Task<Result<string?>> ObterShaDaTagAsync(string grupoCaminho, long projetoId, string nome, CancellationToken cancellationToken = default);

        // Todas as issues do projeto (abertas e fechadas), paginadas por dentro.
        Task<Result<IReadOnlyList<IssueGitLabDto>>> ListarIssuesAsync(string grupoCaminho, long projetoId, CancellationToken cancellationToken = default);

        // Todas as MRs com alvo `main` (qualquer estado), paginadas por dentro.
        Task<Result<IReadOnlyList<MergeRequestGitLabDto>>> ListarMergeRequestsAsync(string grupoCaminho, long projetoId, CancellationToken cancellationToken = default);

        // Sucesso com null = o projeto não existe (404) ou o bot não o enxerga (403).
        Task<Result<ProjetoDoGrupoGitLabDto?>> ObterProjetoAsync(string grupoCaminho, long projetoId, CancellationToken cancellationToken = default);

        // `Minimum role to use pipeline variables` do projeto; null = o GitLab não informou (o cadastro não trava por isso).
        Task<Result<string?>> ObterPapelDasVariaveisAsync(string grupoCaminho, long projetoId, CancellationToken cancellationToken = default)
            => Task.FromResult(Result<string?>.Sucesso(null));

        // ---- Escrita como Ação do bot (P2b, ADR-0010) ----

        // GET na MR por iid: estado, branch de origem, SHA da cabeça e status da pipeline da cabeça.
        // 404 -> gitlab.mr-nao-encontrada; 401/403 -> gitlab.sem-permissao.
        Task<Result<MergeRequestDaAcaoGitLabDto>> ObterMergeRequestAsync(
            string grupoCaminho, long projetoId, long mrIid, CancellationToken cancellationToken = default);

        // Lê os corpos das notas da MR (paginado por dentro), para o executor procurar o marcador de idempotência
        // `<!-- esteira-acao:<chave> -->` antes de comentar. 404 -> gitlab.mr-nao-encontrada; 401/403 -> gitlab.sem-permissao.
        Task<Result<IReadOnlyList<string>>> ListarNotasMergeRequestAsync(
            string grupoCaminho, long projetoId, long mrIid, CancellationToken cancellationToken = default);

        // Cria uma nota na MR e devolve o id dela. O corpo já vem formatado (o texto do humano entra citado).
        // 404 -> gitlab.mr-nao-encontrada; 401/403 -> gitlab.sem-permissao.
        Task<Result<long>> ComentarMergeRequestAsync(
            string grupoCaminho, long projetoId, long mrIid, string corpo, CancellationToken cancellationToken = default);

        // Fecha a MR e devolve o estado que o GitLab informou (esperado: closed).
        Task<Result<MergeRequestDaAcaoGitLabDto>> FecharMergeRequestAsync(
            string grupoCaminho, long projetoId, long mrIid, CancellationToken cancellationToken = default);

        // Reabre a MR (capacidade da porta; nenhuma rota da P2b a pede) e devolve o estado informado (esperado: opened).
        Task<Result<MergeRequestDaAcaoGitLabDto>> ReabrirMergeRequestAsync(
            string grupoCaminho, long projetoId, long mrIid, CancellationToken cancellationToken = default);

        // Mergeia a MR com merge commit, sem squash e sem apagar a branch de origem, e devolve o estado informado
        // (esperado: merged). O merge só vale se a cabeça da MR ainda for `sha`. 409/406/405 -> gitlab.merge-recusado; 404 -> gitlab.mr-nao-encontrada.
        Task<Result<MergeRequestDaAcaoGitLabDto>> MergearMergeRequestAsync(
            string grupoCaminho, long projetoId, long mrIid, string sha, CancellationToken cancellationToken = default);

        // Cria trigger token do Projeto com a descrição recebida e devolve id e token. O token nunca é logado.
        Task<Result<TriggerTokenGitLabDto>> CriarTriggerTokenAsync(
            string grupoCaminho, long projetoId, string descricao, CancellationToken cancellationToken = default);

        // Lista os trigger tokens do Projeto (paginado por dentro), para a limpeza dos `esteira-acao-*` antigos.
        // A listagem não devolve o valor do token. 401/403 -> gitlab.sem-permissao.
        Task<Result<IReadOnlyList<TriggerTokenListadoGitLabDto>>> ListarTriggerTokensAsync(
            string grupoCaminho, long projetoId, CancellationToken cancellationToken = default);

        // Apaga o trigger token do Projeto. Sucesso também quando ele já não existe (404): apagar é idempotente.
        Task<Result> ApagarTriggerTokenAsync(
            string grupoCaminho, long projetoId, long triggerTokenId, CancellationToken cancellationToken = default);

        // Dispara a pipeline pelo trigger token na ref informada, com as variáveis recebidas no dicionário, e devolve
        // o id da pipeline criada. O trigger token autentica a chamada e nunca vai para erro nem log.
        Task<Result<long>> CriarPipelinePorTriggerAsync(
            string grupoCaminho, long projetoId, string triggerToken, string referencia,
            IReadOnlyDictionary<string, string> variaveis, CancellationToken cancellationToken = default);

        // GET no status da pipeline por id.
        Task<Result<PipelineGitLabDto>> ObterPipelineAsync(
            string grupoCaminho, long projetoId, long pipelineId, CancellationToken cancellationToken = default);

        // Cancela a pipeline por id (usado quando o prazo do preview esgota). Devolve o status informado.
        // 404/409/422 (já terminal, apagada ou expirada): gitlab.nao-cancelavel (definitivo); 401/403: gitlab.sem-permissao; o resto: gitlab.indisponivel.
        Task<Result<PipelineGitLabDto>> CancelarPipelineAsync(
            string grupoCaminho, long projetoId, long pipelineId, CancellationToken cancellationToken = default);

        // ---- Fluxo (E4, ADR-0010): o bot escolhe o SHA e cria/apaga a tag `fluxo/<id>` ----

        // SHA da pipeline MAIS RECENTE da referência (a `main`), de qualquer origem e status, só se ela está `success`.
        // Mais recente falhada/cancelada/em andamento ou nenhuma pipeline -> gitlab.sem-pipeline-verde (NotFound), que a
        // abertura da Entrega traduz em entrega.main-vermelha. Verde antigo atrás de um vermelho não serve.
        Task<Result<string>> ObterUltimoShaVerdeAsync(
            string grupoCaminho, long projetoId, string referencia, CancellationToken cancellationToken = default);

        // A pipeline mais recente da referência, de qualquer status; sucesso com null = não há nenhuma.
        Task<Result<PipelineGitLabDto?>> ObterUltimaPipelineAsync(
            string grupoCaminho, long projetoId, string referencia, CancellationToken cancellationToken = default)
            => Task.FromResult(Result<PipelineGitLabDto?>.Sucesso(null));

        // Cria a tag no SHA. Idempotente: tag que já aponta para o mesmo SHA é sucesso; em outro SHA -> gitlab.tag-ja-existe (Conflict).
        Task<Result> CriarTagAsync(
            string grupoCaminho, long projetoId, string nome, string sha, CancellationToken cancellationToken = default);

        // Apaga a tag. Idempotente: tag que não existe (404) é sucesso.
        Task<Result> ApagarTagAsync(
            string grupoCaminho, long projetoId, string nome, CancellationToken cancellationToken = default);

        // ---- Limpeza da Fatia (E8) ----

        // Cria a issue no projeto (o workspace) e devolve o iid. Precisa do escopo `api` do token e do papel de Reporter ou mais no projeto.
        // 401/403 -> gitlab.sem-permissao; o resto -> gitlab.indisponivel.
        Task<Result<long>> CriarIssueAsync(
            string grupoCaminho, long projetoId, string titulo, string descricao, IReadOnlyList<string> labels, CancellationToken cancellationToken = default);

        // ---- Lembrete de limpeza (E8b) ----

        // Corpos das notas da issue (paginado por dentro), para o lembrete procurar o marcador `<!-- esteira-limpeza:<CÓDIGO>:<AAAA-Www> -->`.
        // 404 -> gitlab.issue-nao-encontrada; 401/403 -> gitlab.sem-permissao; o resto -> gitlab.indisponivel.
        Task<Result<IReadOnlyList<string>>> ListarNotasDaIssueAsync(
            string grupoCaminho, long projetoId, long iid, CancellationToken cancellationToken = default);

        // Cria uma nota na issue e devolve o id dela. Mesmos erros de ListarNotasDaIssueAsync.
        Task<Result<long>> ComentarIssueAsync(
            string grupoCaminho, long projetoId, long iid, string corpo, CancellationToken cancellationToken = default);
    }
}
