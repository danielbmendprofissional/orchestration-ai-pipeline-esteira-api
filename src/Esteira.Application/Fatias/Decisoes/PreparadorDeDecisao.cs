using Esteira.Application.Aplicacoes;
using Esteira.Application.Fatias.Consultas;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Fatias;

namespace Esteira.Application.Fatias.Decisoes
{
    // Erros das decisões sobre a Fatia (spec P2, "Regras de recusa"). Os de Aprovar/Reprovar entram nas tasks seguintes.
    public static class DecisaoErros
    {
        public static readonly Erro FatiaNaoEncontrada = new(
            "fatia.nao-encontrada", "Fatia não encontrada no mapa desta Aplicação.", TipoErro.NotFound);

        public static readonly Erro SemMrAberta = new(
            "fatia.sem-mr-aberta", "A Fatia precisa estar Em revisão, com merge request aberta.", TipoErro.Conflict);

        public static readonly Erro ReviewJaPedido = new(
            "fatia.review-ja-pedido", "O review desta Fatia já foi pedido.", TipoErro.Conflict);

        // Aprovar com alguma MR aberta sem pipeline `success`: a mensagem lista as MRs (ex.: "api !3, frontend !8").
        public static Erro CiNaoVerde(IEnumerable<MrAbertaDaFatia> mrs) => new(
            "fatia.ci-nao-verde",
            "Há MR aberta sem pipeline verde: " + string.Join(", ", mrs.Select(m => $"{PainelErros.Texto(m.Repositorio)} !{m.Iid}")) + ".",
            TipoErro.Conflict);

        public static Erro RepositorioSemCadastro(IEnumerable<RepositorioFatia> faltam) => new(
            "fatia.repositorio-sem-cadastro",
            $"A Fatia pede o repositório {string.Join(" e ", faltam.Select(PainelErros.Texto))}, que a aplicação não tem cadastrado. Cadastre o projeto antes de aprovar.",
            TipoErro.Conflict);

        public static readonly Erro DecisaoEmAndamento = new(
            "fatia.decisao-em-andamento", "Já há uma decisão (aprovar, reprovar ou reabrir) desta Fatia em andamento.", TipoErro.Conflict);

        public static readonly Erro ComentarioInvalido = new(
            "fatia.comentario-invalido", "O comentário é obrigatório e deve ter de 1 a 2000 caracteres.", TipoErro.Validation);

        // Reabrir: a Fatia não está em correção (nenhuma MR fechada para reabrir).
        public static readonly Erro SemMrFechada = new(
            "fatia.sem-mr-fechada", "A Fatia precisa estar em correção, com merge request fechada para reabrir.", TipoErro.Conflict);

        // Ação de aprovar, reprovar ou reabrir ainda pedida ou executando na Fatia.
        public static bool HaDecisaoEmAndamento(IEnumerable<AcaoBotEntity> acoes) => acoes.Any(a =>
            a.Tipo is TipoAcaoBot.Aprovar or TipoAcaoBot.Reprovar or TipoAcaoBot.Reabrir && a.Estado is EstadoAcaoBot.Pedida or EstadoAcaoBot.Executando);

        public static readonly Erro PessoaNaoRegistrada = new(
            "acesso.pessoa-nao-registrada", "Sua pessoa ainda não foi registrada na Esteira. Entre de novo.", TipoErro.Unauthorized);
    }

    // MR aberta da Fatia num repositório de código da Aplicação. `ProjetoId` é o id interno do Projeto cadastrado.
    public sealed record MrAbertaDaFatia(RepositorioFatia Repositorio, long ProjetoId, long Iid, string? StatusPipeline);

    // MR fechada que o Reabrir tem como alvo (a de maior iid do repositório).
    public sealed record MrFechadaDaFatia(RepositorioFatia Repositorio, long ProjetoId, long Iid);

    // O que as decisões têm em comum depois de autorizar e reler o GitLab: a Fatia como está agora e suas MRs abertas
    // (por repositório, da mais antiga para a mais nova). `MrsFechadas` só vem preenchida na variante do Reabrir.
    public sealed record DecisaoPreparada(
        long AplicacaoId, string Sub, AplicacaoNoPainel Aplicacao, FatiaLida Fatia, IReadOnlyList<MrAbertaDaFatia> MrsAbertas,
        IReadOnlyList<MrFechadaDaFatia>? MrsFechadas = null);

    // Regras comuns de Abrir review, Aprovar e Reprovar: papel (404/403), estado fresco do GitLab, Fatia existente e Em revisão com MR aberta.
    public sealed class PreparadorDeDecisao(
        IAcessoAplicacaoQuery acesso, IAutorizacaoAplicacao autorizacao, IPainelAplicacaoQuery apps, IPainelDeFatias painel, IUsuarioAtual usuario)
    {
        private static readonly Erro GitLabIndisponivel = new(
            "gitlab.indisponivel", "Não foi possível ler o GitLab agora. Tente novamente.", TipoErro.Failure);

        public async Task<Result<DecisaoPreparada>> PrepararAsync(
            Guid aplicacaoPublicId, string codigo, OperacaoAplicacao operacao, CancellationToken cancellationToken = default)
        {
            var carga = await CarregarAsync(aplicacaoPublicId, codigo, operacao, cancellationToken);
            if (!carga.IsSuccess)
                return carga;

            var p = carga.Value;
            var abertas = p.Fatia.Estado.Estado != EstadoDaFatia.EmRevisao
                ? []
                : (p.Fatia.Detalhe?.Mrs ?? [])
                    .Where(m => string.Equals(m.Estado, "opened", StringComparison.OrdinalIgnoreCase))
                    .OrderBy(m => m.Iid)
                    .Select(m => (Mr: m, Projeto: p.Aplicacao.Projetos.FirstOrDefault(x => x.Repositorio == m.Repositorio)))
                    .Where(x => x.Projeto is not null)
                    .Select(x => new MrAbertaDaFatia(x.Mr.Repositorio, x.Projeto!.Id, x.Mr.Iid, x.Mr.StatusPipeline))
                    .ToList();

            if (abertas.Count == 0)
                return Result<DecisaoPreparada>.Falha(DecisaoErros.SemMrAberta);

            return Result<DecisaoPreparada>.Sucesso(p with { MrsAbertas = abertas });
        }

        // Variante do Reabrir: Fatia Em revisão em correção. O alvo é a MR fechada de maior iid de cada repositório que não
        // tem MR aberta nem mergeada; sem nenhuma, fatia.sem-mr-fechada.
        public async Task<Result<DecisaoPreparada>> PrepararEmCorrecaoAsync(
            Guid aplicacaoPublicId, string codigo, OperacaoAplicacao operacao, CancellationToken cancellationToken = default)
        {
            var carga = await CarregarAsync(aplicacaoPublicId, codigo, operacao, cancellationToken);
            if (!carga.IsSuccess)
                return carga;

            var p = carga.Value;
            if (p.Fatia.Estado.Estado != EstadoDaFatia.EmRevisao || !p.Fatia.Estado.EmCorrecao)
                return Result<DecisaoPreparada>.Falha(DecisaoErros.SemMrFechada);

            var mrs = p.Fatia.Detalhe?.Mrs ?? [];
            bool Eh(MrDaGaveta m, string estado) => string.Equals(m.Estado, estado, StringComparison.OrdinalIgnoreCase);
            var fechadas = mrs
                .Where(m => Eh(m, "closed") && !mrs.Any(o => o.Repositorio == m.Repositorio && (Eh(o, "opened") || Eh(o, "merged"))))
                .GroupBy(m => m.Repositorio)
                .Select(g => g.OrderByDescending(m => m.Iid).First())
                .Select(m => (Mr: m, Projeto: p.Aplicacao.Projetos.FirstOrDefault(x => x.Repositorio == m.Repositorio)))
                .Where(x => x.Projeto is not null)
                .Select(x => new MrFechadaDaFatia(x.Mr.Repositorio, x.Projeto!.Id, x.Mr.Iid))
                .OrderBy(m => m.Repositorio)
                .ToList();

            if (fechadas.Count == 0)
                return Result<DecisaoPreparada>.Falha(DecisaoErros.SemMrFechada);

            return Result<DecisaoPreparada>.Sucesso(p with { MrsFechadas = fechadas });
        }

        // Papel (404/403), estado fresco do GitLab e Fatia existente; cada variante escolhe as MRs alvo.
        private async Task<Result<DecisaoPreparada>> CarregarAsync(
            Guid aplicacaoPublicId, string codigo, OperacaoAplicacao operacao, CancellationToken cancellationToken)
        {
            var id = await acesso.ResolverIdAsync(aplicacaoPublicId, cancellationToken);
            if (id is null)
                return Result<DecisaoPreparada>.Falha(AutorizacaoAplicacao.NaoEncontrada);

            var autorizado = await autorizacao.AutorizarAsync(id.Value, operacao, cancellationToken);
            if (!autorizado.IsSuccess)
                return Result<DecisaoPreparada>.Falha(autorizado.Errors.ToArray());

            var visiveis = await apps.ListarVisiveisAsync(usuario.Id, usuario.EhMor, cancellationToken);
            var app = visiveis.FirstOrDefault(a => a.Id == aplicacaoPublicId);
            if (app is null)
                return Result<DecisaoPreparada>.Falha(AutorizacaoAplicacao.NaoEncontrada);

            // Estado fresco: nada de instantâneo guardado para decidir.
            var lido = await painel.ObterFrescoAsync(app.Entrada, cancellationToken);
            switch (lido.Situacao)
            {
                case SituacaoDoPainel.SemWorkspace:
                    return Result<DecisaoPreparada>.Falha(PainelErros.SemWorkspace);
                case SituacaoDoPainel.Falha:
                    return Result<DecisaoPreparada>.Falha(lido.Erro ?? GitLabIndisponivel);
            }

            var fatia = lido.Fatias.FirstOrDefault(f => string.Equals(f.Codigo, codigo?.Trim(), StringComparison.OrdinalIgnoreCase));
            if (fatia is null)
                return Result<DecisaoPreparada>.Falha(DecisaoErros.FatiaNaoEncontrada);

            return Result<DecisaoPreparada>.Sucesso(new DecisaoPreparada(id.Value, usuario.Id, app, fatia, []));
        }
    }
}
