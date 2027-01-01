namespace Esteira.Application.Fatias
{
    // E1a: `Flag` (`flag:` da spec), `DependeDe` (coluna do mapa; sempre lista) e `EntregaId` (Fatia em Entrega aberta; some da aba prontas).
    // Linha do Painel. `Estado`: planejada | com-spec | em-execucao | em-revisao | pronta-para-entrega.
    // `Repositorios`: api | frontend. Todo texto vem do GitLab como dado; nunca é HTML.
    public sealed record FatiaDoPainelDto(
        Guid AplicacaoId, string Aplicacao, string Sigla, string Codigo, string Titulo, string Estado, string? Progresso,
        bool EmCorrecao, bool FormatoAnterior, string? Risco, string Status, bool StatusReconhecido,
        IReadOnlyList<string> Repositorios, bool SpecDisponivel,
        Decisoes.AcoesDaFatiaDto? Acoes = null, Decisoes.ReviewDaFatiaDto? Review = null, string? Decisao = null,
        bool Flag = true, IReadOnlyList<string>? DependeDe = null, Guid? EntregaId = null,
        LiberacaoDoPainelDto? Liberacao = null, PermissoesDaLiberacaoDto? Permissoes = null,
        bool Contract = false, ExclusaoDaFatiaDto? Exclusao = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Aviso = null,
        // Só nas Fatias Em revisão: as MRs abertas com o CI de cada uma, e a pipeline do review pedido (a mais nova).
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<MrEmRevisaoDto>? Mrs = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? PipelineDoReview = null,
        // Só nas Fatias Em revisão com preview no ar: quando ele será apagado.
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? PreviewExpiraEm = null);

    // `Ci`: o status da pipeline da MR como o GitLab devolve (nulo = sem pipeline).
    public sealed record MrEmRevisaoDto(string Repositorio, long Iid, string? Link, string? Ci);

    // E8: a Fatia excluída enquanto Pronta (`FatiaExcluida`); só com `Features:E8` ligada. `IssueDeLimpeza` nulo = o GitLab falhou ao criar.
    // `PodePedirLimpeza` (JSON `podePedirLimpeza`): sem issue, com workspace cadastrado e a pessoa com `ExcluirFatia` (a linha Excluída tem `podeExcluir=false`).
    public sealed record ExclusaoDaFatiaDto(
        string ExcluidaPor, string Motivo, int IdadeDias, bool SemFlag, Entregas.Liberacao.IssueDeLimpezaDto? IssueDeLimpeza, bool PodePedirLimpeza = false,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] bool? LimpezaPendente = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] bool? Vencida = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] int? PrazoDias = null);

    // E7b: só nas linhas aguardando-liberacao/liberada/excluida (nulo nas demais, e com `Features:E7b` desligada).
    // `Estado`: aguardando | liberando | liberada | falha-ao-liberar | excluida. `IdadeDias`: dias inteiros desde a publicação (UTC).
    // `EntregaId`: PublicId da Entrega de origem. Nome e motivo são dado (nunca HTML).
    public sealed record LiberacaoDoPainelDto(
        string Estado, int IdadeDias, bool LiberadaDepois,
        // X7: nulos já não saíam no JSON (NullValueHandling.Ignore); o atributo diz isso ao OpenAPI.
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? DecididaPor,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? ExcluidaPor,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? MotivoExclusao,
        Guid EntregaId,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] bool? Vencida = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] int? PrazoDias = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? PipelineUrl = null);

    public sealed record PermissoesDaLiberacaoDto(bool PodeLiberar, bool PodeExcluir);

    // `Codigo`: painel.sem-workspace | gitlab.bot-nao-configurado | gitlab.indisponivel | painel.indisponivel.
    public sealed record AvisoDoPainelDto(Guid AplicacaoId, string Aplicacao, string Codigo, string Mensagem);

    // Estado da leitura de cada Aplicação consultada. `GeradoEm` nulo = nada foi lido.
    public sealed record AplicacaoDoPainelDto(Guid Id, string Nome, string Sigla, DateTimeOffset? GeradoEm, bool Desatualizado);

    // Fatias por aba, com a busca e o Projeto do pedido (a aba escolhida não filtra).
    public sealed record ContagemDasAbasDto(int Andamento, int Prontas, int EmEntrega, int Aguardando, int Liberadas, int Todas);

    // Resposta de GET /fatias. A página sai nos headers X-*; `Itens` é só a página pedida.
    public sealed record PainelListaDto(
        IReadOnlyList<FatiaDoPainelDto> Itens, int Pagina, int TamanhoPagina, int Total,
        IReadOnlyList<AvisoDoPainelDto> Avisos, IReadOnlyList<AplicacaoDoPainelDto> Aplicacoes,
        DateTimeOffset? GeradoEm, bool Desatualizado, ContagemDasAbasDto? Contagem = null)
    {
        public int TotalPaginas => TamanhoPagina <= 0 ? 0 : (int)Math.Ceiling(Total / (double)TamanhoPagina);
    }

    // Gaveta. Todo `Link*` é montado de ids e caminhos conhecidos; null quando não há de onde montar.
    public sealed record GavetaSpecDto(bool Disponivel, string? Caminho, string? Link, string? Risco, bool FormatoAnterior);

    public sealed record GavetaIssueDto(long Numero, string? Titulo, string? Estado, string? Link);

    public sealed record GavetaMrDto(long Iid, string Titulo, string Estado, string Branch, string? StatusPipeline, string? Link, string? LinkBranch);

    public sealed record GavetaRepositorioDto(string Repositorio, string? Branch, string? LinkBranch, IReadOnlyList<GavetaMrDto> Mrs);

    // `LinkCommit`: o commit da task; sem `sha`, o link da branch do repositório da task (ou do único com branch).
    public sealed record GavetaTaskDto(
        string Codigo, int Numero, long Issue, string? LinkIssue, bool Feita, bool EmAndamento, bool ReviewPass,
        string? Sha, string? Executor, string? Repositorio, string? LinkCommit);

    public sealed record GavetaDto(
        Guid AplicacaoId, string Codigo, string Titulo, string Estado, string? Progresso, bool EmCorrecao, bool FormatoAnterior,
        GavetaSpecDto Spec, GavetaIssueDto? Mae, IReadOnlyList<GavetaIssueDto> Filhas,
        IReadOnlyList<GavetaRepositorioDto> Repositorios, IReadOnlyList<GavetaTaskDto> Tasks,
        Decisoes.AcoesDaFatiaDto? Acoes = null, Decisoes.ReviewDaFatiaDto? Review = null, string? Decisao = null,
        IReadOnlyList<Decisoes.AcaoDaFatiaDto>? AcoesPedidas = null);
}
