using System.Text;
using Esteira.Application.Fatias;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Domain.Common.Resultados;

using Esteira.Application.Fatias.Decisoes;

namespace Esteira.Application.Entregas.Liberacao
{
    // `Link` é o caminho da issue no GitLab, a partir da raiz da instância (`/<workspace>/-/issues/<n>`); nulo se o caminho do workspace não é conhecido.
    public sealed record IssueDeLimpezaDto(long Numero, string? Link);

    // E8.3: onde e com o que criar a issue "Limpeza da Fatia <código>": o workspace da Aplicação e as linhas de link (spec e MRs da Fatia).
    public sealed record DestinoDaLimpeza(string GrupoCaminho, long WorkspaceId, string? WorkspaceCaminho, IReadOnlyList<string> Links)
    {
        // Sem workspace cadastrado não há onde criar a issue: nulo. `fatia` nula (não lida do Painel) deixa a descrição sem links.
        public static DestinoDaLimpeza? De(AplicacaoNoPainel app, FatiaLida? fatia)
        {
            if (app.WorkspaceId is null)
                return null;

            var links = new List<string>();
            if (fatia?.CaminhoSpec is { Length: > 0 } spec && app.WorkspaceCaminho is not null)
                links.Add($"Spec: /{app.WorkspaceCaminho}/-/blob/main/{spec}");
            foreach (var mr in fatia?.Detalhe?.Mrs ?? [])
                if (app.CaminhoDe(mr.Repositorio) is { } caminho)
                    links.Add($"MR ({mr.Repositorio.ToString().ToLowerInvariant()}): {caminho}!{mr.Iid}");

            return new DestinoDaLimpeza(app.GrupoCaminho, app.WorkspaceId.Value, app.WorkspaceCaminho, links);
        }

        public string? LinkDaIssue(long numero) => WorkspaceCaminho is null ? null : $"/{WorkspaceCaminho}/-/issues/{numero}";

        public IssueDeLimpezaDto Issue(long numero) => new(numero, LinkDaIssue(numero));
    }

    // E8.3 (ADR-0021, ADR-0023 passo 3): a Esteira só cria a issue de pedido; a linha `<código>-L` e a spec são do `/fatia` rodado nela.
    public interface IPedidoDeLimpeza
    {
        // Procura issue aberta com o título (para não duplicar) e cria só se não achar. Devolve o número (iid). GitLab fora = falha.
        Task<Result<long>> PedirAsync(DestinoDaLimpeza destino, string codigoFatia, string motivo, string excluidaPor, CancellationToken cancellationToken = default);
    }

    // Exclusão mútua do listar+criar da issue de limpeza por chave (Aplicação+Fatia): dois pedidos simultâneos nunca criam duas issues.
    // O lock vale até o `DisposeAsync` do retorno (a espera cabe na vida do pedido; sem tempo-limite próprio além do cancelamento).
    public interface ITravaDaLimpeza
    {
        Task<IAsyncDisposable> TravarAsync(string chave, CancellationToken cancellationToken = default);
    }

    public sealed class PedidoDeLimpeza(IGitLab gitlab, ITravaDaLimpeza? trava = null) : IPedidoDeLimpeza
    {
        public const string Rotulo = "ready-for-human";

        public static string Titulo(string codigo) => $"Limpeza da Fatia {codigo}";

        public async Task<Result<long>> PedirAsync(
            DestinoDaLimpeza destino, string codigoFatia, string motivo, string excluidaPor, CancellationToken cancellationToken = default)
        {
            await using var _ = trava is null ? null : await trava.TravarAsync($"limpeza:{destino.WorkspaceId}:{codigoFatia.ToUpperInvariant()}", cancellationToken);
            return await ListarECriarAsync(destino, codigoFatia, motivo, excluidaPor, cancellationToken);
        }

        private async Task<Result<long>> ListarECriarAsync(
            DestinoDaLimpeza destino, string codigoFatia, string motivo, string excluidaPor, CancellationToken cancellationToken)
        {
            var titulo = Titulo(codigoFatia);

            var existentes = await gitlab.ListarIssuesAsync(destino.GrupoCaminho, destino.WorkspaceId, cancellationToken);
            if (!existentes.IsSuccess)
                return Result<long>.Falha([.. existentes.Errors]);

            var aberta = existentes.Value.FirstOrDefault(i =>
                string.Equals(i.Estado, "opened", StringComparison.OrdinalIgnoreCase) && string.Equals(i.Titulo, titulo, StringComparison.Ordinal));
            if (aberta is not null)
                return Result<long>.Sucesso(aberta.Iid);

            return await gitlab.CriarIssueAsync(destino.GrupoCaminho, destino.WorkspaceId, titulo, Descricao(destino, codigoFatia, motivo, excluidaPor), [Rotulo], cancellationToken);
        }

        // Nome é dado de fora: sem quebra de linha nem crase (não abre título, lista nem bloco) e entre crases.
        private static string NomeSeguro(string nome)
        {
            var linhas = nome.Replace("`", "").Split(['\r', '\n', '\u2028', '\u2029'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return $"`{string.Join(' ', linhas)}`";
        }

        private static string Descricao(DestinoDaLimpeza destino, string codigo, string motivo, string excluidaPor)
        {
            var d = new StringBuilder();
            d.AppendLine($"A Fatia {codigo} foi excluída por {NomeSeguro(excluidaPor)}. O código dela continua na `main` até esta limpeza.");
            d.AppendLine();
            d.AppendLine("**Motivo:**");
            d.AppendLine();
            d.AppendLine(string.Join('\n', CitacaoDoHumano.SemMencoes(motivo).ReplaceLineEndings("\n").Split('\n').Select(l => "> " + l)));
            if (destino.Links.Count > 0)
            {
                d.AppendLine();
                d.AppendLine("**Links:**");
                d.AppendLine();
                foreach (var link in destino.Links)
                    d.AppendLine($"- {link}");
            }

            d.AppendLine();
            d.AppendLine($"Rode `/fatia {codigo}-L` nesta issue.");
            return d.ToString().ReplaceLineEndings("\n");
        }
    }
}
