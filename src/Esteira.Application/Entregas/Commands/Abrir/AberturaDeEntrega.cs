using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas.Queries.Abertura;
using Esteira.Application.Fatias;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Fatias;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using MediatR;

namespace Esteira.Application.Entregas.Commands.Abrir
{
    // Fluxo como o cliente o manda (E1a): só códigos de Fatia e o tipo da mudança em texto; o servidor resolve o resto.
    public sealed record FluxoDaSelecao(Guid ProjetoId, string? TipoMudanca, IReadOnlyList<string>? Fatias);

    // Abertura por seleção (E1a): resolve os códigos pelo Painel, aplica as travas e chama o `AbrirEntregaCommand`.
    public interface IAberturaDeEntrega
    {
        Task<Result<Guid>> AbrirAsync(Guid aplicacaoId, string? nome, IReadOnlyList<FluxoDaSelecao>? fluxos, CancellationToken cancellationToken = default,
            bool rollbackConfirmado = false);
    }

    public sealed class AberturaDeEntrega(
        IPainelAplicacaoQuery aplicacoes, IPainelDeFatias painel, IEntregasDasFatiasQuery entregas, IAberturaQuery abertura,
        IAcessoAplicacaoQuery acesso, IAutorizacaoAplicacao autorizacao, IUsuarioAtual usuario, IMediator mediator, IOpcoesDaEntrega? opcoes = null) : IAberturaDeEntrega
    {
        private const int NomeMaximo = 80;

        private static readonly Erro SemPermissao = new(
            "entrega.sem-permissao", "Só Membro da Aplicação ou MOR abre uma Entrega.", TipoErro.Forbidden);

        private static readonly Erro NomeInvalido = new(
            "entrega.nome-invalido", $"O nome da Entrega é obrigatório e tem até {NomeMaximo} caracteres.", TipoErro.Failure);

        private static readonly Erro SemFatias = new(
            "entrega.sem-fatias", "Escolha ao menos uma Fatia para abrir a Entrega.", TipoErro.Failure);

        private static readonly Erro TipoInvalido = new(
            "fluxo.tipo-invalido", "O tipo da mudança deve ser minor ou major.", TipoErro.Validation);

        private static readonly Erro ProjetoInvalido = new(
            "entrega.projeto-invalido", "O Projeto não pertence à Aplicação, está inativo ou aparece em mais de um Fluxo.", TipoErro.Validation);

        public static Erro FatiaEmEntrega(string codigo) => new(
            "entrega.fatia-em-entrega", $"A Fatia {codigo} já está numa Entrega aberta.", TipoErro.Conflict);

        // ADR-0025: sem ler a spec não dá para saber se a Fatia tem flag; falha fechada em vez de assumir "com flag".
        public static Erro FlagDesconhecido(string codigo) => new(
            "entrega.flag-desconhecido", $"Não foi possível ler a spec da Fatia {codigo}, então não se sabe se ela tem flag; tente de novo quando a spec estiver legível.", TipoErro.Failure);

        private static Result<Guid> Falha(string codigo, string mensagem) => Result<Guid>.Falha(new Erro(codigo, mensagem, TipoErro.Failure));

        public async Task<Result<Guid>> AbrirAsync(
            Guid aplicacaoId, string? nome, IReadOnlyList<FluxoDaSelecao>? fluxos, CancellationToken cancellationToken = default,
            bool rollbackConfirmado = false)
        {
            var visiveis = await aplicacoes.ListarVisiveisAsync(usuario.Id, usuario.EhMor, cancellationToken);
            var app = visiveis.FirstOrDefault(a => a.Id == aplicacaoId);
            var id = app is null ? null : await acesso.ResolverIdAsync(app.Id, cancellationToken);
            if (app is null || id is null)
                return AutorizacaoAplicacao.NaoEncontrada;

            var permissao = await autorizacao.ObterAcessoAsync(id.Value, cancellationToken);
            if (!permissao.EhMor && !permissao.TemPapel)
                return AutorizacaoAplicacao.NaoEncontrada;
            if (!permissao.Pode(OperacaoAplicacao.AbrirEntrega))
                return SemPermissao;

            var nomeLimpo = nome?.Trim() ?? string.Empty;
            if (nomeLimpo.Length is 0 or > NomeMaximo)
                return Result<Guid>.Falha(NomeInvalido);

            // Item nulo vindo do JSON (`[null]`) não pode virar exceção/500: fluxo nulo = sem Fatia; código nulo = código vazio (inexistente).
            if (fluxos is not null && fluxos.Any(f => f is null))
                return Result<Guid>.Falha(SemFatias);
            var selecao = (fluxos ?? []).Select(f => f with { Fatias = f.Fatias?.Select(c => c ?? string.Empty).ToList() }).ToList();
            if (selecao.Count == 0 || selecao.Any(f => (f.Fatias ?? []).Count == 0))
                return Result<Guid>.Falha(SemFatias);

            var tipos = new List<TipoMudanca>();
            foreach (var f in selecao)
            {
                var texto = f.TipoMudanca?.Trim();
                if (string.Equals(texto, "minor", StringComparison.OrdinalIgnoreCase))
                    tipos.Add(TipoMudanca.Minor);
                else if (string.Equals(texto, "major", StringComparison.OrdinalIgnoreCase))
                    tipos.Add(TipoMudanca.Major);
                else
                    return Result<Guid>.Falha(TipoInvalido);
            }

            var projetos = await abertura.ListarProjetosAsync(app.Id, cancellationToken);
            if (selecao.Any(f => projetos.All(p => p.Id != f.ProjetoId)) || selecao.Select(f => f.ProjetoId).Distinct().Count() != selecao.Count)
                return Result<Guid>.Falha(ProjetoInvalido);

            var lido = await painel.ObterFrescoAsync(app.Entrada, cancellationToken);
            if (lido.Situacao == SituacaoDoPainel.Falha && lido.Erro is { } erroDoPainel)
                return Result<Guid>.Falha(erroDoPainel);

            var porCodigo = lido.Fatias.GroupBy(f => f.Codigo.ToUpperInvariant()).ToDictionary(g => g.Key, g => g.First());
            var codigos = selecao.SelectMany(f => f.Fatias!).Select(c => c.Trim().ToUpperInvariant()).Distinct().ToList();

            var ausentes = codigos.Where(c => !porCodigo.ContainsKey(c)).ToList();
            if (ausentes.Count > 0)
                return await RecusaDeAusenteAsync(visiveis, app, ausentes[0], cancellationToken);

            // E8 (só com Features:E8): a Fatia com `FatiaExcluida` não é Pronta.
            var exclusoes = opcoes?.E8Ligada == true
                ? new ExclusoesDaAbertura(await abertura.ListarFatiasExcluidasAsync(app.Id, cancellationToken), app.WorkspaceCaminho)
                : null;
            var naoPronta = codigos.FirstOrDefault(c => porCodigo[c].Estado.Estado != EstadoDaFatia.ProntaParaEntrega || exclusoes?.Contem(c) == true);
            if (naoPronta is not null)
                return Falha("entrega.fatia-nao-pronta", $"A Fatia {naoPronta} não está Pronta para Entrega.");

            var jaEmEntrega = await entregas.ListarAsync(app.Id, cancellationToken);
            var ocupada = codigos.FirstOrDefault(jaEmEntrega.ContainsKey);
            if (ocupada is not null)
                return Result<Guid>.Falha(FatiaEmEntrega(ocupada));

            var flagDesconhecido = codigos.FirstOrDefault(c => !porCodigo[c].FlagConhecido);
            if (flagDesconhecido is not null)
                return Result<Guid>.Falha(FlagDesconhecido(porCodigo[flagDesconhecido].Codigo));

            var traducao = ProjetosPorRepositorio.De(projetos);
            var projetosDe = codigos.ToDictionary(c => c, c => traducao.Tocados(porCodigo[c].Repositorios).ToHashSet());
            foreach (var codigo in codigos)
            {
                var emFluxos = selecao.Where(f => f.Fatias!.Any(c => c.Trim().ToUpperInvariant() == codigo)).Select(f => f.ProjetoId).ToHashSet();
                if (!emFluxos.SetEquals(projetosDe[codigo]))
                    return Falha(
                        "entrega.fatia-projeto-incompleto",
                        $"A Fatia {codigo} tem que vir em todos os Projetos que ela toca, e só neles.");
            }

            foreach (var codigo in codigos)
                foreach (var dependencia in (porCodigo[codigo].DependeDe ?? []).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    var achada = lido.Fatias.FirstOrDefault(f => f.Codigo.Equals(dependencia, StringComparison.OrdinalIgnoreCase));
                    if (!AvisosDeAbertura.Satisfeita(achada, jaEmEntrega.ContainsKey(dependencia.ToUpperInvariant())))
                        return Falha(
                            "entrega.dependencia-ausente",
                            $"A Fatia {codigo} depende da {dependencia}, que não está Pronta para Entrega, em Entrega nem feita.");
                }

            var tocados = selecao.Select(f => f.ProjetoId).ToHashSet();
            var limpeza = AvisosDeAbertura.Limpezas(lido.Fatias, traducao.Mapa, codigos, exclusoes)
                .Where(p => tocados.Contains(p.ProjetoId))
                .SelectMany(p => p.Itens.Where(i => i.Bloqueia)).FirstOrDefault();
            if (limpeza is not null)
                return Falha(
                    "entrega.projeto-com-limpeza-pendente",
                    $"A limpeza {limpeza.Codigo} da Fatia {limpeza.Fatia} (sem flag) ainda não foi feita num Projeto da seleção; conclua-a antes de abrir uma Entrega nova."
                    + (limpeza.Issue?.Link is { } link ? $" Issue de limpeza: {link}" : string.Empty));

            var desconhecida = lido.Fatias.FirstOrDefault(f =>
                f.Estado.Estado == EstadoDaFatia.ProntaParaEntrega && !f.FlagConhecido && f.LimpezaDe is null && exclusoes?.Contem(f.Codigo) != true
                && !codigos.Contains(f.Codigo.ToUpperInvariant()) && !jaEmEntrega.ContainsKey(f.Codigo.ToUpperInvariant())
                && traducao.Tocados(f.Repositorios).Any(tocados.Contains));
            if (desconhecida is not null)
                return Result<Guid>.Falha(FlagDesconhecido(desconhecida.Codigo));

            var obrigatoria = lido.Fatias.FirstOrDefault(f =>
                f.Estado.Estado == EstadoDaFatia.ProntaParaEntrega && !f.Flag && f.LimpezaDe is null && exclusoes?.Contem(f.Codigo) != true
                && !codigos.Contains(f.Codigo.ToUpperInvariant()) && !jaEmEntrega.ContainsKey(f.Codigo.ToUpperInvariant())
                && traducao.Tocados(f.Repositorios).Any(tocados.Contains));
            if (obrigatoria is not null)
                return Falha(
                    "entrega.fatia-sem-flag-obrigatoria",
                    $"A Fatia {obrigatoria.Codigo} não tem flag e está Pronta num Projeto da seleção: ela vai junto e precisa ser selecionada.");

            var comando = new AbrirEntregaCommand(
                app.Id,
                selecao.Select((f, i) => new FluxoParaAbrir(
                    f.ProjetoId, tipos[i],
                    f.Fatias!.Select(c => c.Trim().ToUpperInvariant()).Distinct()
                        .Select(c => new FatiaParaAbrir(porCodigo[c].Codigo, porCodigo[c].Flag, porCodigo[c].Contract)).ToList())).ToList(),
                nomeLimpo, ReservarFatias: true, RollbackConfirmado: rollbackConfirmado);
            return await mediator.Send(comando, cancellationToken);
        }

        // Código que esta Aplicação não tem: se outra Aplicação visível o tem, é de outra; senão, não existe.
        private async Task<Result<Guid>> RecusaDeAusenteAsync(
            IReadOnlyList<AplicacaoNoPainel> visiveis, AplicacaoNoPainel app, string codigo, CancellationToken cancellationToken)
        {
            var outras = visiveis.Where(a => a.Id != app.Id).Select(a => a.Entrada).ToList();
            var resultados = outras.Count == 0 ? [] : await painel.ObterAsync(outras, cancellationToken);
            return resultados.Any(r => r.Fatias.Any(f => f.Codigo.Equals(codigo, StringComparison.OrdinalIgnoreCase)))
                ? Falha("entrega.fatia-de-outra-aplicacao", $"A Fatia {codigo} é de outra Aplicação.")
                : Falha("entrega.fatia-inexistente", $"A Fatia {codigo} não existe no mapa da Aplicação.");
        }
    }

    public sealed record AbrirEntregaPorSelecaoCommand(Guid AplicacaoId, string? Nome, IReadOnlyList<FluxoDaSelecao>? Fluxos,
        bool RollbackConfirmado = false)
        : IRequest<Result<Guid>>;

    public sealed class AbrirEntregaPorSelecaoHandler(IAberturaDeEntrega abertura) : IRequestHandler<AbrirEntregaPorSelecaoCommand, Result<Guid>>
    {
        public Task<Result<Guid>> Handle(AbrirEntregaPorSelecaoCommand request, CancellationToken cancellationToken)
            => abertura.AbrirAsync(request.AplicacaoId, request.Nome, request.Fluxos, cancellationToken, request.RollbackConfirmado);
    }
}
