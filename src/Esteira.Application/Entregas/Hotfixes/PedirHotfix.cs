using System.Text;
using System.Text.RegularExpressions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas.Liberacao;
using Esteira.Application.Fatias;
using Esteira.Application.Fatias.Consultas;
using Esteira.Application.Fatias.Decisoes;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using MediatR;

namespace Esteira.Application.Entregas.Hotfixes
{
    // E3c.2 (ADR-0027). `Executor`: agente | humano.
    public sealed record PedirHotfixCommand(Guid AplicacaoId, Guid? ProjetoId, string? Motivo, string? Executor) : IRequest<Result<HotfixPedidoDto>>;

    public sealed record HotfixPedidoDto(long Issue, string? LinkIssue, Guid ProjetoId, string Motivo, string Executor);

    // Cria a issue `Hotfix: <motivo>` no workspace e grava o pedido. A trava vale do listar até o commit: o pedido igual que chega junto
    // só lista depois de a issue e o pedido do primeiro existirem, e devolve os mesmos (idempotente).
    public sealed class PedirHotfixHandler(
        IAutorizacaoAplicacao autorizacao, IAcessoAplicacaoQuery acesso, IAplicacaoRepositorio aplicacoes, IProjetoRepositorio projetos,
        IPessoaRepositorio pessoas, IPedidoDeHotfixRepositorio pedidos, IGitLab gitlab, ITravaDaLimpeza trava, IUsuarioAtual usuario,
        IUnitOfWork uow, IAuditoria auditoria, TimeProvider relogio, LinksDoGitLab links)
        : IRequestHandler<PedirHotfixCommand, Result<HotfixPedidoDto>>
    {
        private static readonly Erro ExecutorInvalido = new(
            "hotfix.executor-invalido", "O executor do hotfix deve ser 'agente' ou 'humano'.", TipoErro.Validation);

        private static readonly Erro ProjetoInvalido = new(
            "hotfix.projeto-invalido", "O Projeto não pertence à Aplicação ou está inativo.", TipoErro.Validation);

        private static readonly Erro Conflito = new(
            "hotfix.conflito", "Outro pedido de hotfix foi gravado ao mesmo tempo. Recarregue e tente de novo.", TipoErro.Conflict);

        public async Task<Result<HotfixPedidoDto>> Handle(PedirHotfixCommand request, CancellationToken cancellationToken)
        {
            var aplicacaoId = await acesso.ResolverIdAsync(request.AplicacaoId, cancellationToken);
            if (aplicacaoId is null)
                return AutorizacaoAplicacao.NaoEncontrada;

            var permissao = await autorizacao.ObterAcessoAsync(aplicacaoId.Value, cancellationToken);
            if (!permissao.Pode(OperacaoAplicacao.Ver))
                return AutorizacaoAplicacao.NaoEncontrada;
            // Quem pede hotfix é quem abre Entrega: Membro ou MOR.
            if (!permissao.Pode(OperacaoAplicacao.AbrirEntrega))
                return AutorizacaoAplicacao.PapelInsuficiente;

            ExecutorDoHotfix? executor = request.Executor switch
            {
                "agente" => ExecutorDoHotfix.Agente,
                "humano" => ExecutorDoHotfix.Humano,
                _ => null,
            };
            if (executor is null)
                return ExecutorInvalido;

            var aplicacao = await aplicacoes.ObterAsync(aplicacaoId.Value, cancellationToken);
            if (aplicacao is null)
                return AutorizacaoAplicacao.NaoEncontrada;

            var projeto = request.ProjetoId is { } id ? await projetos.ObterPorPublicIdAsync(id, cancellationToken) : null;
            if (projeto is null)
                return ProjetoInvalido;

            var motivo = PedidoDeHotfixEntity.ValidarPedido(aplicacao, projeto, request.Motivo);
            if (!motivo.IsSuccess)
                return Result<HotfixPedidoDto>.Falha([.. motivo.Errors]);

            if (aplicacao.WorkspaceGitLabId is not { } workspace)
                return PainelErros.SemWorkspace;

            var pessoa = await pessoas.ObterPorSubAsync(usuario.Id, cancellationToken);
            if (pessoa is null)
                return DecisaoErros.PessoaNaoRegistrada;

            var titulo = Titulo(motivo.Value);
            await using var _ = await trava.TravarAsync($"hotfix:{workspace}:{titulo}", cancellationToken);

            var issues = await gitlab.ListarIssuesAsync(aplicacao.GrupoGitLabCaminho, workspace, cancellationToken);
            if (!issues.IsSuccess)
                return Result<HotfixPedidoDto>.Falha([.. issues.Errors]);

            // Issue aberta com o mesmo título: com pedido deste Projeto é o mesmo hotfix; sem pedido é a sobra de uma gravação que falhou.
            long? sobra = null;
            foreach (var issue in issues.Value.Where(i => string.Equals(i.Estado, "opened", StringComparison.OrdinalIgnoreCase)
                         && string.Equals(i.Titulo, titulo, StringComparison.Ordinal)).OrderBy(i => i.Iid))
            {
                var existente = await pedidos.ObterAsync(aplicacao.Id, issue.Iid, cancellationToken);
                if (existente is null)
                    sobra ??= issue.Iid;
                else if (existente.ProjetoId == projeto.Id && !await pedidos.EntregaConcluidaDoPedidoAsync(existente.Id, cancellationToken))
                    return Resposta(aplicacao, projeto, existente);
            }

            var numero = sobra;
            if (numero is null)
            {
                var criada = await gitlab.CriarIssueAsync(aplicacao.GrupoGitLabCaminho, workspace, titulo,
                    Descricao(projeto, motivo.Value, executor.Value, usuario.Nome), [PedidoDeLimpeza.Rotulo], cancellationToken);
                if (!criada.IsSuccess)
                    return Result<HotfixPedidoDto>.Falha([.. criada.Errors]);
                numero = criada.Value;
            }

            var pedido = PedidoDeHotfixEntity.Criar(
                aplicacao, projeto, numero.Value, motivo.Value, executor.Value, pessoa, relogio.GetUtcNow().UtcDateTime);
            if (!pedido.IsSuccess)
                return Result<HotfixPedidoDto>.Falha([.. pedido.Errors]);

            await uow.BeginTransactionAsync();
            try
            {
                await pedidos.AdicionarAsync(pedido.Value, cancellationToken);
                auditoria.Registrar("PedidoDeHotfix", pedido.Value.PublicId, AcaoAuditoria.Criou, null,
                    new { issue = numero.Value, projetoId = projeto.PublicId, executor = request.Executor },
                    new DadosDoRegistro(aplicacao.Id, CategoriaAuditoria.Entrega, UsuarioNome: usuario.Nome,
                        Verbo: "pediu o hotfix", ObjetoCodigo: $"#{numero.Value}", ObjetoNome: motivo.Value));
                await uow.SaveChangesAsync();
                await uow.CommitAsync();
                return Resposta(aplicacao, projeto, pedido.Value);
            }
            catch (Exception ex) when (ex is ConcorrenciaOtimistaException or ViolacaoDeUnicidadeException)
            {
                await uow.RollbackAsync();
                uow.DescartarRastreamento();

                // Outra gravação ficou com a issue: se é o mesmo pedido, devolve o dele.
                var vencedor = await pedidos.ObterAsync(aplicacao.Id, numero.Value, cancellationToken);
                return vencedor is not null && vencedor.ProjetoId == projeto.Id && vencedor.Motivo == motivo.Value
                    ? Resposta(aplicacao, projeto, vencedor)
                    : Conflito;
            }
            catch
            {
                await uow.RollbackAsync();
                throw;
            }
        }

        private Result<HotfixPedidoDto> Resposta(AplicacaoEntity aplicacao, ProjetoEntity projeto, PedidoDeHotfixEntity pedido)
            => Result<HotfixPedidoDto>.Sucesso(new(
                pedido.IssueNumero, links.Issue(aplicacao.WorkspaceGitLabCaminho, pedido.IssueNumero), projeto.PublicId, pedido.Motivo,
                Texto(pedido.Executor)));

        private static string Texto(ExecutorDoHotfix executor) => executor == ExecutorDoHotfix.Agente ? "agente" : "humano";

        // O título também notifica menção no GitLab: o '@' vira o de largura total (mesmo tamanho, não menciona).
        private static string Titulo(string motivo) => $"Hotfix: {motivo.Replace('@', '＠')}";

        // Texto de fora só dentro de código: ali o GitLab não menciona nem executa quick action.
        private static string Descricao(ProjetoEntity projeto, string motivo, ExecutorDoHotfix executor, string quemPediu)
        {
            var maiorSequencia = Regex.Matches(motivo, "`+").Select(m => m.Length).DefaultIfEmpty(0).Max();
            var cerca = new string('`', Math.Max(3, maiorSequencia + 1));

            var d = new StringBuilder();
            d.Append($"Hotfix pedido por {EmLinha(quemPediu)} no Projeto {EmLinha(projeto.Caminho)} (executor: {Texto(executor)}).\n\n");
            d.Append("**Motivo:**\n\n");
            d.Append($"{cerca}text\n{motivo}\n{cerca}\n\n");
            d.Append("A correção sai de um branch `hotfix/*`, com MR para a `main` que cite esta issue.\n");
            return d.ToString();
        }

        // Sem quebra de linha nem crase, entre crases (mesmo cuidado do PedidoDeLimpeza).
        private static string EmLinha(string valor)
            => $"`{string.Join(' ', valor.Replace("`", "").Split(['\r', '\n', '\u2028', '\u2029'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))}`";
    }
}
