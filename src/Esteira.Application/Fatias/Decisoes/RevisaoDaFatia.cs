using Esteira.Application.Aplicacoes;
using Esteira.Application.Common.Extensions;
using Esteira.Application.Fatias.Consultas;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Fatias;
using Esteira.Domain.Fatias;

namespace Esteira.Application.Fatias.Decisoes
{
    // `Motivo` quando `Pode` é falso: papel | sem-mr-aberta | sem-mr-fechada | ci-nao-verde | decisao-em-andamento | review-ja-pedido | repositorio-sem-cadastro.
    public sealed record PermissaoDaAcaoDto(bool Pode, string? Motivo);

    public sealed record AcoesDaFatiaDto(PermissaoDaAcaoDto PodeAbrirReview, PermissaoDaAcaoDto PodeAprovar, PermissaoDaAcaoDto PodeReprovar, PermissaoDaAcaoDto PodeReabrir);

    // `Estado`: nenhum | pedido | aberto | falhou. `Link` só com o review aberto, Fatia que toca o front e `Review:UrlModelo` válido.
    public sealed record ReviewDaFatiaDto(string Estado, string? Link);

    // `Comentario` só na Ação de Reprovar (texto do humano, nunca HTML).
    public sealed record AcaoDaFatiaDto(
        Guid Id, string Tipo, string Estado, string? Repositorio, long MrIid, string? PedidaPor, DateTime PedidaEm, DateTime AtualizadaEm,
        string? CodigoErro, string? Comentario, PermissaoDaAcaoDto PodeReexecutar);

    // `Decisao`: nenhuma | aprovando | reprovando | reabrindo | falhou.
    public sealed record RevisaoDaFatia(AcoesDaFatiaDto Acoes, ReviewDaFatiaDto Review, string Decisao, IReadOnlyList<AcaoDaFatiaDto> Lista);

    // Regras de apresentação da P2 (spec, "Painel e gaveta"): só papel, estado da Fatia e Ações gravadas; nada vem do GitLab além
    // do que a P1 já leu (MRs abertas e o pipeline de cada uma).
    public static class DerivadorDeRevisao
    {
        public const string Papel = "papel";
        public const string SemMrAberta = "sem-mr-aberta";
        public const string SemMrFechada = "sem-mr-fechada";
        public const string CiNaoVerde = "ci-nao-verde";
        public const string RepositorioSemCadastro = "repositorio-sem-cadastro";
        public const string DecisaoEmAndamento = "decisao-em-andamento";
        public const string ReviewJaPedido = "review-ja-pedido";
        public const string NaoFalhou = "nao-falhou";
        public const string NaoEUltima = "nao-e-a-ultima";

        private static readonly PermissaoDaAcaoDto Sim = new(true, null);

        public static RevisaoDaFatia Derivar(
            AcessoAplicacao acesso, AplicacaoNoPainel app, FatiaLida fatia, IReadOnlyList<AcaoNaFatia> acoes, string? urlModelo)
        {
            var daFatia = acoes.Where(a => AcaoBotEntity.EhDeReview(a.Tipo) && string.Equals(a.FatiaCodigo, fatia.Codigo, StringComparison.OrdinalIgnoreCase))
                .OrderBy(a => a.PedidaEm).ToList();

            var abertas = fatia.Estado.Estado != EstadoDaFatia.EmRevisao
                ? []
                : (fatia.Detalhe?.Mrs ?? []).Where(m => string.Equals(m.Estado, "opened", StringComparison.OrdinalIgnoreCase)).ToList();

            // Alvo do Reabrir (mesma regra do preparador): Fatia em correção, MR fechada de maior iid por repositório sem outra aberta/mergeada.
            var todas = fatia.Detalhe?.Mrs ?? [];
            bool Eh(MrDaGaveta m, string e) => string.Equals(m.Estado, e, StringComparison.OrdinalIgnoreCase);
            var fechadas = fatia.Estado.Estado != EstadoDaFatia.EmRevisao || !fatia.Estado.EmCorrecao
                ? []
                : todas.Where(m => Eh(m, "closed") && !todas.Any(o => o.Repositorio == m.Repositorio && (Eh(o, "opened") || Eh(o, "merged"))))
                    .GroupBy(m => m.Repositorio).Select(g => g.OrderByDescending(m => m.Iid).First())
                    .Where(m => app.Projetos.Any(p => p.Repositorio == m.Repositorio)).ToList();

            // A mesma escolha do comando Abrir review: a MR aberta mais antiga de cada repositório.
            var alvos = abertas.GroupBy(m => m.Repositorio).OrderBy(g => g.Key).Select(g => g.OrderBy(m => m.Iid).First())
                .Select(m => (Mr: m, ProjetoId: app.Projetos.FirstOrDefault(p => p.Repositorio == m.Repositorio)?.Id ?? 0)).ToList();

            var review = DerivarReview(app, fatia, daFatia, alvos, urlModelo);
            var decisao = DerivarDecisao(daFatia);
            var emAndamento = daFatia.Any(a => a.Tipo is TipoAcaoBot.Aprovar or TipoAcaoBot.Reprovar or TipoAcaoBot.Reabrir && a.Estado is EstadoAcaoBot.Pedida or EstadoAcaoBot.Executando);

            PermissaoDaAcaoDto Barrar(OperacaoAplicacao operacao, Func<PermissaoDaAcaoDto?> mais)
                => !acesso.Pode(operacao) ? new(false, Papel)
                    : abertas.Count == 0 ? new(false, SemMrAberta)
                    : mais() ?? Sim;

            var podeAbrir = Barrar(OperacaoAplicacao.AbrirReview, () => alvos.Any(a => daFatia.Any(x =>
                    x.Tipo == TipoAcaoBot.AbrirReview && x.ProjetoId == a.ProjetoId && x.MrIid == a.Mr.Iid
                    && x.Estado is EstadoAcaoBot.Pedida or EstadoAcaoBot.Executando or EstadoAcaoBot.Confirmada))
                ? new(false, ReviewJaPedido) : null);
            var podeAprovar = Barrar(OperacaoAplicacao.DecidirFatia, () =>
                emAndamento ? new(false, DecisaoEmAndamento)
                // Sem o projeto cadastrado, o Aprovar mergearia só uma parte da Fatia.
                : fatia.Repositorios.Any(r => app.Projetos.All(p => p.Repositorio != r)) ? new(false, RepositorioSemCadastro)
                : abertas.Any(m => !string.Equals(m.StatusPipeline, "success", StringComparison.OrdinalIgnoreCase)) ? new(false, CiNaoVerde)
                : null);
            var podeReprovar = Barrar(OperacaoAplicacao.DecidirFatia, () => emAndamento ? new(false, DecisaoEmAndamento) : null);

            var podeReabrir = !acesso.Pode(OperacaoAplicacao.DecidirFatia) ? new PermissaoDaAcaoDto(false, Papel)
                : fechadas.Count == 0 ? new(false, SemMrFechada)
                : emAndamento ? new(false, DecisaoEmAndamento)
                : Sim;

            // Reexecutar (P2b): papel da operação do pedido original, falhou, última do tipo na MR, MR ainda aberta e, nas decisões,
            // nenhuma outra em andamento. As mesmas regras do comando; o comando relê tudo no GitLab e no banco.
            PermissaoDaAcaoDto PodeReexecutar(AcaoNaFatia a)
            {
                var operacao = a.Tipo == TipoAcaoBot.AbrirReview ? OperacaoAplicacao.AbrirReview : OperacaoAplicacao.DecidirFatia;
                if (!acesso.Pode(operacao))
                    return new(false, Papel);
                if (a.Estado != EstadoAcaoBot.Falhou)
                    return new(false, NaoFalhou);
                if (daFatia.Skip(daFatia.IndexOf(a) + 1).Any(x => x.Tipo == a.Tipo && x.ProjetoId == a.ProjetoId && x.MrIid == a.MrIid))
                    return new(false, NaoEUltima);
                var alvosDaMr = a.Tipo == TipoAcaoBot.Reabrir ? fechadas : abertas;
                if (!alvosDaMr.Any(m => m.Iid == a.MrIid && app.Projetos.FirstOrDefault(p => p.Repositorio == m.Repositorio)?.Id == a.ProjetoId))
                    return new(false, a.Tipo == TipoAcaoBot.Reabrir ? SemMrFechada : SemMrAberta);
                if (a.Tipo is TipoAcaoBot.Aprovar or TipoAcaoBot.Reprovar or TipoAcaoBot.Reabrir && emAndamento)
                    return new(false, DecisaoEmAndamento);
                return Sim;
            }

            var lista = daFatia.Select(a => new AcaoDaFatiaDto(
                a.Id, EnumKebab.Texto(a.Tipo), EnumKebab.Texto(a.Estado), a.Repositorio is { } r ? PainelErros.Texto(r) : null, a.MrIid,
                a.PedidaPor, a.PedidaEm, a.AtualizadaEm, a.CodigoErro, a.Tipo == TipoAcaoBot.Reprovar ? a.Comentario : null, PodeReexecutar(a))).ToList();

            return new RevisaoDaFatia(new AcoesDaFatiaDto(podeAbrir, podeAprovar, podeReprovar, podeReabrir), review, decisao, lista);
        }

        private static ReviewDaFatiaDto DerivarReview(
            AplicacaoNoPainel app, FatiaLida fatia, List<AcaoNaFatia> daFatia, List<(MrDaGaveta Mr, long ProjetoId)> alvos, string? urlModelo)
        {
            // Estado de cada MR-alvo pela última Ação de abrir-review que não foi cancelada; preview apagado volta a "nenhum".
            var estados = alvos.Select(a => daFatia
                .Where(x => x.Tipo == TipoAcaoBot.AbrirReview && x.ProjetoId == a.ProjetoId && x.MrIid == a.Mr.Iid
                    && (x.Estado != EstadoAcaoBot.Cancelada || x.CodigoErro == AcaoBotEntity.CodigoPreviewApagado))
                .Select(x => x.Estado == EstadoAcaoBot.Cancelada ? null : (EstadoAcaoBot?)x.Estado).LastOrDefault()).ToList();

            if (estados.Count == 0 || estados.All(e => e is null))
                return new ReviewDaFatiaDto("nenhum", null);

            if (estados.All(e => e == EstadoAcaoBot.Confirmada))
                return new ReviewDaFatiaDto("aberto", fatia.Repositorios.Contains(RepositorioFatia.Frontend) ? MontarLink(urlModelo, fatia.Codigo, app.Projetos.FirstOrDefault(p => p.Repositorio == RepositorioFatia.Frontend)) : null);

            return new ReviewDaFatiaDto(estados.Any(e => e == EstadoAcaoBot.Falhou) ? "falhou" : "pedido", null);
        }

        private static string DerivarDecisao(List<AcaoNaFatia> daFatia)
        {
            var decisoes = daFatia.Where(a => a.Tipo is TipoAcaoBot.Aprovar or TipoAcaoBot.Reprovar or TipoAcaoBot.Reabrir).ToList();
            var viva = decisoes.LastOrDefault(a => a.Estado is EstadoAcaoBot.Pedida or EstadoAcaoBot.Executando);
            if (viva is not null)
                return viva.Tipo switch { TipoAcaoBot.Aprovar => "aprovando", TipoAcaoBot.Reabrir => "reabrindo", _ => "reprovando" };

            return decisoes.LastOrDefault()?.Estado == EstadoAcaoBot.Falhou ? "falhou" : "nenhuma";
        }

        // `https` com `{fatia}` e, se o modelo pedir, `{dominio}` e `{app}` do Projeto de front. O código entra em minúsculo e só se
        // for letra, número ou hífen. Inválido = sem link (nunca erro).
        private static string? MontarLink(string? modelo, string codigo, ProjetoNoPainel? front)
        {
            if (string.IsNullOrWhiteSpace(modelo) || !modelo.Contains("{fatia}", StringComparison.Ordinal)
                || codigo.Length == 0 || !codigo.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
                return null;

            var url = modelo.Trim().Replace("{fatia}", codigo.ToLowerInvariant(), StringComparison.Ordinal);
            if (front is not null)
            {
                var (dominio, nome) = NomeDaApp.De(front.Caminho, front.AppName);
                url = url.Replace("{dominio}", dominio, StringComparison.Ordinal).Replace("{app}", nome, StringComparison.Ordinal);
            }

            if (url.Contains('{', StringComparison.Ordinal))
                return null;
            return Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.Host.Length > 0 ? url : null;
        }
    }

    // O que o Painel carregou de Ações e papéis para as Aplicações da resposta; `Montar` devolve null com a flag desligada.
    public sealed class ContextoDeRevisao
    {
        public static readonly ContextoDeRevisao Desligado = new(null, new Dictionary<Guid, (AcessoAplicacao, IReadOnlyList<AcaoNaFatia>)>());

        private readonly string? _urlModelo;
        private readonly Dictionary<Guid, (AcessoAplicacao Acesso, IReadOnlyList<AcaoNaFatia> Acoes)> _porAplicacao;
        private readonly bool _ligado;

        internal ContextoDeRevisao(string? urlModelo, Dictionary<Guid, (AcessoAplicacao, IReadOnlyList<AcaoNaFatia>)> porAplicacao, bool ligado = false)
        {
            _urlModelo = urlModelo;
            _porAplicacao = porAplicacao.ToDictionary(p => p.Key, p => (p.Value.Item1, p.Value.Item2));
            _ligado = ligado;
        }

        public RevisaoDaFatia? Montar(AplicacaoNoPainel app, FatiaLida fatia)
            => _ligado && _porAplicacao.TryGetValue(app.Id, out var x) ? DerivadorDeRevisao.Derivar(x.Acesso, app, fatia, x.Acoes, _urlModelo) : null;

        // A pipeline do review pedido por último nesta Fatia (só o Projeto Angular cria uma).
        public AcaoNaFatia? UltimoReviewComPipeline(AplicacaoNoPainel app, string codigo)
            => _ligado && _porAplicacao.TryGetValue(app.Id, out var x)
                ? x.Acoes.LastOrDefault(a => a.Tipo == TipoAcaoBot.AbrirReview && a.PipelineId is not null && string.Equals(a.FatiaCodigo, codigo, StringComparison.OrdinalIgnoreCase))
                : null;

        internal static ContextoDeRevisao Ligado(string? urlModelo, Dictionary<Guid, (AcessoAplicacao, IReadOnlyList<AcaoNaFatia>)> porAplicacao)
            => new(urlModelo, porAplicacao, true);
    }

    public sealed class RevisaoDoPainel(
        IOpcoesDeRevisao opcoes, IAcoesDaFatiaQuery query, IAcessoAplicacaoQuery acesso, IAutorizacaoAplicacao autorizacao)
    {
        public async Task<ContextoDeRevisao> CarregarAsync(IReadOnlyList<AplicacaoNoPainel> apps, CancellationToken cancellationToken = default)
        {
            if (!opcoes.Ligado || apps.Count == 0)
                return ContextoDeRevisao.Desligado;

            var acoes = await query.ListarAsync(apps.Select(a => a.Id).ToList(), cancellationToken);
            var porAplicacao = new Dictionary<Guid, (AcessoAplicacao, IReadOnlyList<AcaoNaFatia>)>();
            foreach (var app in apps)
            {
                var id = await acesso.ResolverIdAsync(app.Id, cancellationToken);
                if (id is null)
                    continue;

                var permissao = await autorizacao.ObterAcessoAsync(id.Value, cancellationToken);
                porAplicacao[app.Id] = (permissao, acoes.TryGetValue(app.Id, out var lista) ? lista : []);
            }

            return ContextoDeRevisao.Ligado(opcoes.UrlModelo, porAplicacao);
        }
    }
}
