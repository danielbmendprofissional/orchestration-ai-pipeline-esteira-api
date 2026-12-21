using System.Globalization;
using Esteira.Application.Entregas.Queries.Abertura;
using Esteira.Application.Fatias;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Fatias;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Domain.Entregas;
using Microsoft.Extensions.Logging;

namespace Esteira.Application.Entregas.Liberacao
{
    // Exclusão mútua por Fatia entre réplicas/passadas do lembrete: `null` = outra passada já está com a Fatia (pula-se, sem esperar).
    public interface ITravaDoLembrete
    {
        Task<IAsyncDisposable?> TentarTravarAsync(string chave, CancellationToken cancellationToken = default);
    }

    // E8b.4 (ADR-0025, "Lembrete de dívida (nunca bloqueia)"): uma passada do lembrete semanal. Por Aplicação com `Features:E8b`, comenta na issue de
    // limpeza das Fatias excluídas COM flag que passaram do prazo, cuja issue segue aberta e cuja linha `<código>-L` não está `feito`. Um comentário
    // por Fatia por semana ISO (marcador no corpo, como o `esteira-acao:<chave>` da P2b). Nunca fecha issue, nunca cria linha, nunca bloqueia.
    // Falha do GitLab numa Fatia pula só ela; GitLab ou Painel fora pula a Aplicação (nunca presume). Devolve quantos comentários criou.
    public sealed class LembreteDeLimpeza(
        IGitLab gitlab, IPainelAplicacaoQuery apps, ILiberacoesDoPainelQuery query, IPainelDeFatias painel, IOpcoesDaEntrega opcoes,
        TimeProvider relogio, ILogger<LembreteDeLimpeza> log, ITravaDoLembrete? trava = null)
    {
        private sealed record Candidata(string Codigo, long Issue, int IdadeDias);

        public static string Marcador(string codigo, DateTime agora)
            => $"<!-- esteira-limpeza:{codigo.ToUpperInvariant()}:{ISOWeek.GetYear(agora):D4}-W{ISOWeek.GetWeekOfYear(agora):D2} -->";

        public async Task<int> ExecutarAsync(CancellationToken cancellationToken = default)
        {
            if (!opcoes.E8bLigada)
                return 0;

            var comentarios = 0;
            var agora = relogio.GetUtcNow().UtcDateTime;
            foreach (var app in await apps.ListarVisiveisAsync(string.Empty, true, cancellationToken))
            {
                if (app.WorkspaceId is null)
                    continue;

                try
                {
                    comentarios += await DaAplicacaoAsync(app, agora, cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log.LogWarning("Lembrete de limpeza: a Aplicação {Aplicacao} foi pulada ({Tipo}); tenta na próxima passada.", app.Sigla, ex.GetType().Name);
                }
            }

            return comentarios;
        }

        private async Task<int> DaAplicacaoAsync(AplicacaoNoPainel app, DateTime agora, CancellationToken cancellationToken)
        {
            var ids = new List<Guid> { app.Id };
            var candidatas = new List<Candidata>();
            int Idade(DateTime desde) => Math.Max(0, (int)(agora - desde).TotalDays);

            if ((await query.ListarExclusoesAsync(ids, cancellationToken)).TryGetValue(app.Id, out var exclusoes))
                candidatas.AddRange(exclusoes.Where(x => !x.SemFlag && x.IssueDeLimpezaNumero is not null)
                    .Select(x => new Candidata(x.CodigoFatia.ToUpperInvariant(), x.IssueDeLimpezaNumero!.Value, Idade(x.ExcluidaEm))));
            if ((await query.ListarAsync(ids, cancellationToken)).TryGetValue(app.Id, out var liberacoes))
                candidatas.AddRange(liberacoes.Where(l => l.Estado == EstadoLiberacao.Excluida && !l.SemFlag && l.IssueDeLimpezaNumero is not null)
                    .Select(l => new Candidata(l.CodigoFatia.ToUpperInvariant(), l.IssueDeLimpezaNumero!.Value, Idade(l.ExcluidaEm ?? l.CriadaEm))));

            candidatas = [.. candidatas.Where(c => c.IdadeDias > app.PrazoLimpezaDias).DistinctBy(c => c.Codigo)];
            if (candidatas.Count == 0)
                return 0;

            // Sem leitura fresca do mapa (ou com a cópia velha servida porque o GitLab está fora) não se presume que a linha -L esteja pendente.
            var lido = await painel.ObterAsync(app.Entrada, cancellationToken);
            if (lido.Situacao != SituacaoDoPainel.Ok || lido.Desatualizado)
            {
                log.LogWarning("Lembrete de limpeza: Painel indisponível para a Aplicação {Aplicacao}; pulada.", app.Sigla);
                return 0;
            }

            var issues = await gitlab.ListarIssuesAsync(app.GrupoCaminho, app.WorkspaceId!.Value, cancellationToken);
            if (!issues.IsSuccess)
            {
                log.LogWarning("Lembrete de limpeza: GitLab indisponível para a Aplicação {Aplicacao} ({Codigo}); pulada.", app.Sigla, issues.Errors.FirstOrDefault()?.Code);
                return 0;
            }

            var comentarios = 0;
            foreach (var c in candidatas)
            {
                if (lido.Fatias.Any(f => f.LimpezaDe?.Equals(c.Codigo, StringComparison.OrdinalIgnoreCase) == true && AvisosDeAbertura.Feita(f)))
                    continue;
                if (!issues.Value.Any(i => i.Iid == c.Issue && string.Equals(i.Estado, "opened", StringComparison.OrdinalIgnoreCase)))
                    continue;

                try
                {
                    if (await ComentarAsync(app, c, agora, cancellationToken))
                        comentarios++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log.LogWarning("Lembrete de limpeza: a Fatia {Fatia} foi pulada ({Tipo}).", c.Codigo, ex.GetType().Name);
                }
            }

            return comentarios;
        }

        private async Task<bool> ComentarAsync(AplicacaoNoPainel app, Candidata c, DateTime agora, CancellationToken cancellationToken)
        {
            await using var _ = trava is null ? null : await trava.TentarTravarAsync($"limpeza-lembrete:{app.WorkspaceId}:{c.Codigo}", cancellationToken);
            if (trava is not null && _ is null)
                return false;

            var marcador = Marcador(c.Codigo, agora);
            var notas = await gitlab.ListarNotasDaIssueAsync(app.GrupoCaminho, app.WorkspaceId!.Value, c.Issue, cancellationToken);
            if (!notas.IsSuccess)
            {
                log.LogWarning("Lembrete de limpeza: notas da issue da Fatia {Fatia} não lidas ({Codigo}).", c.Codigo, notas.Errors.FirstOrDefault()?.Code);
                return false;
            }

            if (notas.Value.Any(n => n.Contains(marcador, StringComparison.Ordinal)))
                return false;

            var corpo = $"A limpeza da Fatia `{c.Codigo}` está pendente há {c.IdadeDias} dias (prazo de {app.PrazoLimpezaDias} dias). Rode `/fatia {c.Codigo}-L` nesta issue.\n\n{marcador}";
            var criada = await gitlab.ComentarIssueAsync(app.GrupoCaminho, app.WorkspaceId.Value, c.Issue, corpo, cancellationToken);
            if (!criada.IsSuccess)
            {
                log.LogWarning("Lembrete de limpeza: comentário na issue da Fatia {Fatia} falhou ({Codigo}).", c.Codigo, criada.Errors.FirstOrDefault()?.Code);
                return false;
            }

            return true;
        }
    }
}
