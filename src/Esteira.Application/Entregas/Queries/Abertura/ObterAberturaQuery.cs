using Esteira.Application.Aplicacoes;
using Esteira.Application.Fatias;
using Esteira.Application.Fatias.Consultas;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Fatias;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using MediatR;

namespace Esteira.Application.Entregas.Queries.Abertura
{
    // E1a.2: Projeto de código ativo da Aplicação como a Abertura o lê. `Repositorio` = api | frontend pela stack (null = Projeto que não
    // recebe Fatia); `Versoes` = as versões `X.Y.Z` já atribuídas aos Fluxos do Projeto (a maior é a em produção).
    public sealed record ProjetoDaAbertura(Guid Id, string Nome, RepositorioFatia? Repositorio, IReadOnlyList<Guid> DependeDe, IReadOnlyList<string> Versoes,
        bool HmlDesligado = false,
        // O SHA da maior versão e onde conferi-lo no GitLab.
        string? ShaEmProducao = null, long ProjetoGitLabId = 0, string? Grupo = null,
        // Depois de um rollback: a versão que está de fato em produção (nula quando é a maior de `Versoes`).
        string? VersaoNoAr = null);

    public sealed record RollbackNoAr(
        Guid ProjetoId, DateTime Em, string PedidoPor, string Motivo, IReadOnlyList<string> Fatias, string? VersaoRevertida, string? VersaoAtual);

    // Leitura (EsteiraReadContext), por PublicId da Aplicação.
    public interface IAberturaQuery
    {
        Task<IReadOnlyList<ProjetoDaAbertura>> ListarProjetosAsync(Guid aplicacaoPublicId, CancellationToken cancellationToken = default);

        // E6.7: PublicId dos Projetos da Aplicação com rollback ainda não encerrado ("em rollback": não recebem Entrega nova).
        Task<IReadOnlyList<Guid>> ListarProjetosEmRollbackAsync(Guid aplicacaoPublicId, CancellationToken cancellationToken = default);

        // O último rollback de cada Projeto, quando concluído e sem nada publicado depois: a Abertura avisa e pede a confirmação.
        Task<IReadOnlyList<RollbackNoAr>> ListarRollbacksNoArAsync(Guid aplicacaoPublicId, CancellationToken cancellationToken = default);

        // E6.7: códigos das Fatias canceladas com destino `reverter` (a limpeza delas ainda é devida): ficam fora da seleção de Entrega nova.
        Task<IReadOnlyList<string>> ListarFatiasALimparAsync(Guid aplicacaoPublicId, CancellationToken cancellationToken = default);

        // E8: as Fatias excluídas enquanto Prontas (`FatiaExcluida`): saem da seleção e, sem flag, travam o Projeto até a linha `<código>-L` ficar feito.
        Task<IReadOnlyList<FatiaExcluidaEntity>> ListarFatiasExcluidasAsync(Guid aplicacaoPublicId, CancellationToken cancellationToken = default);
    }


    public sealed record ProjetoDaAberturaDto(Guid Id, string Nome, string? Repositorio, string? VersaoEmProducao, IReadOnlyList<Guid> DependeDe, bool EmRollback = false, bool TemHml = true,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] RollbackNoAr? RollbackRevertido = null,
        // `VersaoEmProducao` é a maior já atribuída (dela sai a próxima); depois de um rollback, esta é a que está em produção.
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? VersaoNoAr = null);

    // `Projetos`: Projetos do cadastro que a Fatia toca (Repositório do mapa -> Projeto da mesma stack). `EntregaId` preenchido = `EmEntrega`.
    public sealed record FatiaDaAberturaDto(
        string Codigo, string Titulo, IReadOnlyList<Guid> Projetos, bool Flag, string? Risco, IReadOnlyList<string> DependeDe,
        bool EmEntrega, Guid? EntregaId, bool Contract = false, bool ALimpar = false);

    public sealed record PermissoesDaAberturaDto(bool PodeAbrir);

    public sealed record FatiaArrastadaDto(string Codigo, string Titulo, bool Flag);

    // O que a Fatia `Fatia` arrasta para a produção do Projeto `ProjetoId` sem ter sido escolhida: as outras Prontas do Projeto fora de Entrega.
    public sealed record VaoJuntoDto(string Fatia, Guid ProjetoId, IReadOnlyList<FatiaArrastadaDto> Arrasta);

    // `Codigo`: a linha `<fatia>-L` do mapa; `Fatia`: a Fatia que ela limpa. `Bloqueia`: Fatia sem flag (ADR-0025); com flag é só dívida.
    // E8: `Issue` = a issue de limpeza pedida na exclusão (nula quando não há exclusão ou o GitLab falhou).
    public sealed record LimpezaPendenteDto(string Codigo, string Fatia, bool Bloqueia, Liberacao.IssueDeLimpezaDto? Issue = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] int? IdadeDias = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] bool? Vencida = null);

    public sealed record LimpezasDoProjetoDto(Guid ProjetoId, IReadOnlyList<LimpezaPendenteDto> Itens);

    // `Fatia` depende de `Dependencia`, que está Pronta (ou numa Entrega) mas ainda sem versão publicada (não `feito` no mapa): só avisa.
    public sealed record DependenciaNaoPublicadaDto(string Fatia, string Dependencia);

    public sealed record AvisosDaAberturaDto(
        IReadOnlyList<VaoJuntoDto> VaoJunto, IReadOnlyList<LimpezasDoProjetoDto> LimpezasPendentes,
        IReadOnlyList<DependenciaNaoPublicadaDto> DependenciaNaoPublicada, IReadOnlyList<JaEmProducaoDto>? JaEmProducao = null);

    // O código da Fatia `Fatia` já está na produção do Projeto `ProjetoId` (foi junto de outra publicação), com o flag desligado.
    public sealed record JaEmProducaoDto(string Fatia, Guid ProjetoId, string Versao);

    public sealed record AberturaDto(
        Guid AplicacaoId, IReadOnlyList<ProjetoDaAberturaDto> Projetos, IReadOnlyList<FatiaDaAberturaDto> Fatias,
        PermissoesDaAberturaDto Permissoes, AvisosDaAberturaDto Avisos);

    public sealed record ObterAberturaQuery(Guid Aplicacao) : IRequest<Result<AberturaDto>>;

    public sealed class ObterAberturaHandler(
        IPainelAplicacaoQuery aplicacoes, IPainelDeFatias painel, IEntregasDasFatiasQuery entregas, IAberturaQuery abertura,
        IAcessoAplicacaoQuery acesso, IAutorizacaoAplicacao autorizacao, IUsuarioAtual usuario, IOpcoesDaOrquestracao? opcoes = null,
        IOpcoesDaEntrega? opcoesDaEntrega = null, TimeProvider? relogio = null,
        IGitLab? gitlab = null, IHistoricoDoGitLab? historico = null, IContencaoEmProducaoRepositorio? contencoes = null)
        : IRequestHandler<ObterAberturaQuery, Result<AberturaDto>>
    {
        public async Task<Result<AberturaDto>> Handle(ObterAberturaQuery request, CancellationToken cancellationToken)
        {
            var visiveis = await aplicacoes.ListarVisiveisAsync(usuario.Id, usuario.EhMor, cancellationToken);
            var app = visiveis.FirstOrDefault(a => a.Id == request.Aplicacao);
            var id = app is null ? null : await acesso.ResolverIdAsync(app.Id, cancellationToken);
            if (app is null || id is null)
                return Result<AberturaDto>.Falha(AutorizacaoAplicacao.NaoEncontrada);

            var permissao = await autorizacao.ObterAcessoAsync(id.Value, cancellationToken);
            if (!permissao.EhMor && !permissao.TemPapel)
                return Result<AberturaDto>.Falha(AutorizacaoAplicacao.NaoEncontrada);

            var resultado = await painel.ObterAsync(app.Entrada, cancellationToken);
            if (resultado.Situacao == SituacaoDoPainel.Falha && resultado.Erro is { } erro)
                return Result<AberturaDto>.Falha(erro);

            var projetos = await abertura.ListarProjetosAsync(app.Id, cancellationToken);
            var emEntrega = await entregas.ListarAsync(app.Id, cancellationToken);

            var traducao = ProjetosPorRepositorio.De(projetos);
            var porRepositorio = traducao.Mapa;
            IReadOnlyList<Guid> Tocados(IEnumerable<RepositorioFatia> repos) => traducao.Tocados(repos);

            // E6.7: com Features:E6 desligada a leitura é a da E1a (nada de rollback, limpeza nem contract).
            var e6 = opcoes?.E6Ligada == true;
            var emRollback = e6 ? (await abertura.ListarProjetosEmRollbackAsync(app.Id, cancellationToken)).ToHashSet() : [];
            var noAr = e6 ? (await abertura.ListarRollbacksNoArAsync(app.Id, cancellationToken) ?? []) : [];
            var aLimpar = e6 ? (await abertura.ListarFatiasALimparAsync(app.Id, cancellationToken)).Select(c => c.ToUpperInvariant()).ToHashSet() : [];

            // E8 (só com Features:E8): a Fatia com `FatiaExcluida` não é Pronta: fora da lista, da Conferência e das dependências.
            var exclusoes = opcoesDaEntrega?.E8Ligada == true
                ? new ExclusoesDaAbertura(await abertura.ListarFatiasExcluidasAsync(app.Id, cancellationToken), app.WorkspaceCaminho,
                    opcoesDaEntrega.E8bLigada ? app.PrazoLimpezaDias : null, (relogio ?? TimeProvider.System).GetUtcNow().UtcDateTime)
                : null;
            var prontas = resultado.Fatias
                .Where(f => f.Estado.Estado == EstadoDaFatia.ProntaParaEntrega && exclusoes?.Contem(f.Codigo) != true).ToList();
            var fatias = prontas.Select(f =>
            {
                var tem = EntregaDe(emEntrega, f.Codigo, out var entregaId);
                return new FatiaDaAberturaDto(
                    f.Codigo, PainelErros.Cortar(f.Titulo), Tocados(f.Repositorios), f.Flag, f.Risco, f.DependeDe ?? [], tem, tem ? entregaId : null,
                    e6 && f.Contract, aLimpar.Contains(f.Codigo.ToUpperInvariant()));
            }).ToList();

            return Result<AberturaDto>.Sucesso(new AberturaDto(
                app.Id,
                projetos.Select(p => new ProjetoDaAberturaDto(
                    p.Id, p.Nome, p.Repositorio is { } r ? PainelErros.Texto(r) : null, MaiorVersao(p.Versoes), p.DependeDe, emRollback.Contains(p.Id), !p.HmlDesligado,
                    noAr.FirstOrDefault(r => r.ProjetoId == p.Id), p.VersaoNoAr)).ToList(),
                fatias,
                new PermissoesDaAberturaDto(permissao.Pode(OperacaoAplicacao.AbrirEntrega)),
                new AvisosDaAberturaDto(VaoJunto(prontas, emEntrega, porRepositorio), Limpezas(resultado.Fatias, porRepositorio, exclusoes),
                    AvisosDeAbertura.DependenciasNaoPublicadas(prontas, resultado.Fatias, emEntrega),
                    await JaEmProducaoAsync(prontas, projetos, cancellationToken))));
        }

        // Só avisa: falha de leitura no GitLab não esconde a tela nem inventa o aviso.
        // A resposta de cada MR para o commit em produção é guardada: o GitLab só é lido na primeira vez de cada combinação.
        private async Task<List<JaEmProducaoDto>> JaEmProducaoAsync(
            List<FatiaLida> prontas, IReadOnlyList<ProjetoDaAbertura> projetos, CancellationToken ct)
        {
            if (gitlab is null || historico is null || contencoes is null)
                return [];

            var pares = (
                from fatia in prontas
                from mr in (fatia.Detalhe?.Mrs ?? []).Where(m => m.Estado == "merged")
                from projeto in projetos.Where(p => p.Repositorio == mr.Repositorio && p.ShaEmProducao is not null && p.Grupo is not null)
                select (fatia.Codigo, mr.Iid, Projeto: projeto)).ToList();
            if (pares.Count == 0)
                return [];

            var guardadas = (await contencoes.ListarAsync(pares.Select(p => p.Projeto.ShaEmProducao!).Distinct().ToList(), ct))
                .ToDictionary(c => (c.ProjetoGitLabId, c.MrIid, c.ShaEmProducao), c => c.Contido);

            // Duas chamadas ao GitLab por MR ainda não guardada: em paralelo, para a tela não esperar a soma de todas.
            using var vagas = new SemaphoreSlim(LeiturasEmParalelo);
            async Task<ContencaoEmProducaoEntity?> LerAsync(long iid, ProjetoDaAbertura projeto)
            {
                await vagas.WaitAsync(ct);
                try
                {
                    var lida = await gitlab.ObterMergeRequestAsync(projeto.Grupo!, projeto.ProjetoGitLabId, iid, ct);
                    if (!lida.IsSuccess || string.IsNullOrWhiteSpace(lida.Value.ShaDoMerge))
                        return null;
                    var contem = await historico.ContemCommitAsync(projeto.Grupo!, projeto.ProjetoGitLabId, lida.Value.ShaDoMerge, projeto.ShaEmProducao!, ct);
                    return contem.IsSuccess ? ContencaoEmProducaoEntity.Criar(projeto.ProjetoGitLabId, iid, projeto.ShaEmProducao!, contem.Value) : null;
                }
                finally
                {
                    vagas.Release();
                }
            }

            var faltam = pares.Select(p => (p.Iid, p.Projeto))
                .DistinctBy(p => (p.Projeto.ProjetoGitLabId, p.Iid, p.Projeto.ShaEmProducao))
                .Where(p => !guardadas.ContainsKey((p.Projeto.ProjetoGitLabId, p.Iid, p.Projeto.ShaEmProducao!)))
                .Select(p => LerAsync(p.Iid, p.Projeto)).ToList();
            var novas = (await Task.WhenAll(faltam)).OfType<ContencaoEmProducaoEntity>().ToList();
            if (novas.Count > 0)
            {
                await contencoes.GravarAsync(novas, ct);
                foreach (var c in novas)
                    guardadas[(c.ProjetoGitLabId, c.MrIid, c.ShaEmProducao)] = c.Contido;
            }

            return pares
                .Where(p => guardadas.GetValueOrDefault((p.Projeto.ProjetoGitLabId, p.Iid, p.Projeto.ShaEmProducao!)) && (p.Projeto.VersaoNoAr ?? MaiorVersao(p.Projeto.Versoes)) is not null)
                .Select(p => new JaEmProducaoDto(p.Codigo, p.Projeto.Id, p.Projeto.VersaoNoAr ?? MaiorVersao(p.Projeto.Versoes)!))
                .ToList();
        }

        private const int LeiturasEmParalelo = 8;

        private static bool EntregaDe(IReadOnlyDictionary<string, Guid> emEntrega, string codigo, out Guid entregaId)
            => emEntrega.TryGetValue(codigo.ToUpperInvariant(), out entregaId);

        private static string? MaiorVersao(IReadOnlyList<string> versoes)
        {
            VersaoPublicada? maior = null;
            foreach (var texto in versoes)
            {
                var lida = VersaoPublicada.Criar(texto);
                if (lida.IsSuccess && lida.Value.CompareTo(maior) > 0)
                    maior = lida.Value;
            }

            return maior?.ToString();
        }

        // Selecionar a Fatia X do Projeto P leva a main de P inteira: as outras Prontas de P, fora de Entrega, vão juntas.
        private static List<VaoJuntoDto> VaoJunto(
            List<FatiaLida> prontas, IReadOnlyDictionary<string, Guid> emEntrega, Dictionary<RepositorioFatia, List<Guid>> porRepositorio)
        {
            var livres = prontas.Where(f => !EntregaDe(emEntrega, f.Codigo, out _)).ToList();
            var lista = new List<VaoJuntoDto>();
            foreach (var f in livres)
                foreach (var repo in f.Repositorios.Distinct())
                    foreach (var projeto in porRepositorio.GetValueOrDefault(repo) ?? [])
                        lista.Add(new VaoJuntoDto(
                            f.Codigo, projeto,
                            livres.Where(o => o != f && o.Repositorios.Contains(repo))
                                .Select(o => new FatiaArrastadaDto(o.Codigo, PainelErros.Cortar(o.Titulo), o.Flag)).ToList()));
            return lista;
        }

        private static List<LimpezasDoProjetoDto> Limpezas(
            IReadOnlyList<FatiaLida> todas, Dictionary<RepositorioFatia, List<Guid>> porRepositorio, ExclusoesDaAbertura? exclusoes)
            => AvisosDeAbertura.Limpezas(todas, porRepositorio, null, exclusoes);
    }

    // E8: as Fatias excluídas enquanto Prontas (`FatiaExcluida`) da Aplicação, com o workspace para montar o link da issue de limpeza.
    internal sealed record ExclusoesDaAbertura(
        IReadOnlyList<FatiaExcluidaEntity> Fatias, string? WorkspaceCaminho, int? PrazoLimpezaDias = null, DateTime Agora = default)
    {
        public bool Contem(string codigo) => Achar(codigo) is not null;

        public FatiaExcluidaEntity? Achar(string? codigo)
            => Fatias.FirstOrDefault(x => x.CodigoFatia.Equals(codigo, StringComparison.OrdinalIgnoreCase));

        // E8b (só com a flag, que traz o prazo): idade em dias desde a exclusão e `vencida` (idade > prazo da Aplicação).
        public int? Idade(FatiaExcluidaEntity x) => PrazoLimpezaDias is null ? null : Math.Max(0, (int)(Agora - x.ExcluidaEm).TotalDays);

        public bool? Vencida(FatiaExcluidaEntity x) => Idade(x) is { } idade ? idade > PrazoLimpezaDias : null;

        public Liberacao.IssueDeLimpezaDto? Issue(FatiaExcluidaEntity x)
            => x.IssueDeLimpezaNumero is { } n
                ? new(n, WorkspaceCaminho is null ? null : $"/{WorkspaceCaminho}/-/issues/{n}")
                : null;
    }

    // Regras da leitura que a escrita (`AberturaDeEntrega`) repete: uma só fonte para o aviso e para a recusa.
    internal static class AvisosDeAbertura
    {
        public static bool Feita(FatiaLida f) => f.Status.Equals("feito", StringComparison.OrdinalIgnoreCase);

        // Linha `<código>-L` ainda não `feito`: bloqueia se a Fatia que ela limpa não tem flag; com flag é só dívida (ADR-0025).
        // E8: a Fatia excluída enquanto Pronta (`exclusoes`) também entra enquanto a linha `<código>-L` não existe como `feito` no mapa:
        // a linha pendente do mapa leva a issue da exclusão; sem linha no mapa o item nasce da exclusão (`BloqueiaAbertura`).
        public static List<LimpezasDoProjetoDto> Limpezas(IReadOnlyList<FatiaLida> todas, Dictionary<RepositorioFatia, List<Guid>> porRepositorio,
            IReadOnlyCollection<string>? selecionados = null, ExclusoesDaAbertura? exclusoes = null)
        {
            var porProjeto = new Dictionary<Guid, List<LimpezaPendenteDto>>();

            void Adicionar(IEnumerable<RepositorioFatia> repos, LimpezaPendenteDto item)
            {
                foreach (var projeto in repos.Distinct().SelectMany(r => porRepositorio.GetValueOrDefault(r) ?? []))
                {
                    if (!porProjeto.TryGetValue(projeto, out var itens))
                        porProjeto[projeto] = itens = [];
                    itens.Add(item);
                }
            }

            foreach (var l in todas.Where(f => f.LimpezaDe is not null && !Feita(f)))
            {
                // A limpeza que a própria Entrega entrega não bloqueia a abertura.
                if (selecionados is not null && selecionados.Contains(l.Codigo, StringComparer.OrdinalIgnoreCase))
                    continue;
                var alvo = todas.FirstOrDefault(f => f.Codigo.Equals(l.LimpezaDe, StringComparison.OrdinalIgnoreCase));
                var repos = l.Repositorios.Count > 0 ? l.Repositorios : alvo?.Repositorios ?? [];
                var excluida = exclusoes?.Achar(l.LimpezaDe);
                var bloqueia = alvo is { Flag: false } or { FlagConhecido: false } || excluida is { SemFlag: true };
                Adicionar(repos, new LimpezaPendenteDto(l.Codigo, l.LimpezaDe!, bloqueia, excluida is null ? null : exclusoes!.Issue(excluida),
                    excluida is null ? null : exclusoes!.Idade(excluida), excluida is null ? null : exclusoes!.Vencida(excluida)));
            }

            foreach (var x in exclusoes?.Fatias ?? [])
            {
                var linha = $"{x.CodigoFatia}-L";
                // Linha no mapa (pendente já saiu acima; feita não deve nada): a exclusão só cria o item quando a linha ainda não existe.
                if (todas.Any(f => f.Codigo.Equals(linha, StringComparison.OrdinalIgnoreCase)
                                   || x.CodigoFatia.Equals(f.LimpezaDe, StringComparison.OrdinalIgnoreCase)))
                    continue;

                var alvo = todas.FirstOrDefault(f => f.Codigo.Equals(x.CodigoFatia, StringComparison.OrdinalIgnoreCase));
                // Sem a Fatia no mapa os repositórios são desconhecidos: vale para todos os Projetos da Aplicação (nunca deixa de bloquear).
                Adicionar(alvo?.Repositorios ?? [.. porRepositorio.Keys], new LimpezaPendenteDto(linha, x.CodigoFatia, x.BloqueiaAbertura(limpezaFeita: false), exclusoes!.Issue(x), exclusoes.Idade(x), exclusoes.Vencida(x)));
            }

            return porProjeto.Select(p => new LimpezasDoProjetoDto(p.Key, p.Value)).ToList();
        }

        // Dependência Pronta (ou numa Entrega) que ainda não está `feito` no mapa = sem versão publicada. Ausente do mapa não é aviso: é recusa.
        public static bool NaoPublicada(FatiaLida? dependencia, bool emEntrega)
            => dependencia is not null
               && (dependencia.Estado.Estado == EstadoDaFatia.ProntaParaEntrega || emEntrega)
               && !Feita(dependencia);

        // Dependência que a Abertura aceita: Pronta, numa Entrega aberta ou `feito`.
        public static bool Satisfeita(FatiaLida? dependencia, bool emEntrega)
            => emEntrega || (dependencia is not null && (dependencia.Estado.Estado == EstadoDaFatia.ProntaParaEntrega || Feita(dependencia)));

        public static List<DependenciaNaoPublicadaDto> DependenciasNaoPublicadas(
            IReadOnlyList<FatiaLida> prontas, IReadOnlyList<FatiaLida> todas, IReadOnlyDictionary<string, Guid> emEntrega)
        {
            var lista = new List<DependenciaNaoPublicadaDto>();
            foreach (var f in prontas)
                foreach (var d in (f.DependeDe ?? []).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    var achada = todas.FirstOrDefault(x => x.Codigo.Equals(d, StringComparison.OrdinalIgnoreCase));
                    if (NaoPublicada(achada, emEntrega.ContainsKey(d.ToUpperInvariant())))
                        lista.Add(new DependenciaNaoPublicadaDto(f.Codigo, achada?.Codigo ?? d));
                }

            return lista;
        }
    }
}
