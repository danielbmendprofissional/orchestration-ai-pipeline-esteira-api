using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Resultados;

namespace Esteira.Domain.Entregas
{
    // `mudanca` ∈ adicionado | alterado | removido (em minúsculo, como o CI envia).
    public sealed record EndpointMudado(string Metodo, string Caminho, string Mudanca, string? Resumo);

    public sealed record RotaMudada(string Caminho, string Mudanca);

    public sealed record ScreenshotDaRota(string Rota, string Url);

    // E5 (spec 08-notas-de-entrega.md): insumos do CI por Fluxo (não por Fatia), vindos no campo `notas` do esteira-resultado. Texto de
    // terceiro: gravado e devolvido como texto puro. Última gravação vence (índice único em FluxoId; o app substitui).
    public sealed class InsumoDasNotasEntity : EntityBase
    {
        public const int MaxEndpoints = 200;
        public const int MaxRotas = 200;
        public const int MaxScreenshots = 20;
        public const int MaxUrl = 500;
        private const int MaxTexto = 500;

        private InsumoDasNotasEntity() { }

        public long FluxoId { get; private set; }
        public IReadOnlyList<EndpointMudado> Endpoints { get; private set; } = [];
        public IReadOnlyList<RotaMudada> Rotas { get; private set; } = [];
        public IReadOnlyList<ScreenshotDaRota> Screenshots { get; private set; } = [];
        public DateTime RecebidoEm { get; private set; }

        public static Result<InsumoDasNotasEntity> Criar(
            long fluxoId, IReadOnlyList<EndpointMudado>? endpoints, IReadOnlyList<RotaMudada>? rotas, IReadOnlyList<ScreenshotDaRota>? screenshots, DateTime recebidoEm)
        {
            var insumo = new InsumoDasNotasEntity { FluxoId = fluxoId };
            var r = insumo.Substituir(endpoints, rotas, screenshots, recebidoEm);
            return r.IsSuccess ? Result<InsumoDasNotasEntity>.Sucesso(insumo) : Result<InsumoDasNotasEntity>.Falha([.. r.Errors]);
        }

        // Valida tudo antes de trocar: inválido não muda nada.
        public Result Substituir(IReadOnlyList<EndpointMudado>? endpoints, IReadOnlyList<RotaMudada>? rotas, IReadOnlyList<ScreenshotDaRota>? screenshots, DateTime recebidoEm)
        {
            endpoints ??= [];
            rotas ??= [];
            screenshots ??= [];

            var motivo = Validar(endpoints, rotas, screenshots);
            if (motivo is not null)
                return Result.Falha(new Erro("pipeline.corpo-invalido", $"Campo `notas` inválido: {motivo}.", TipoErro.Validation));

            Endpoints = [.. endpoints];
            Rotas = [.. rotas];
            Screenshots = [.. screenshots];
            RecebidoEm = recebidoEm;
            return Result.Sucesso();
        }

        private static string? Validar(IReadOnlyList<EndpointMudado> endpoints, IReadOnlyList<RotaMudada> rotas, IReadOnlyList<ScreenshotDaRota> screenshots)
        {
            if (endpoints.Count > MaxEndpoints) return $"mais de {MaxEndpoints} endpoints";
            if (rotas.Count > MaxRotas) return $"mais de {MaxRotas} rotas";
            if (screenshots.Count > MaxScreenshots) return $"mais de {MaxScreenshots} screenshots";

            foreach (var e in endpoints)
            {
                if (e is null || !Texto(e.Metodo) || !Texto(e.Caminho) || !Mudanca(e.Mudanca) || (e.Resumo is not null && e.Resumo.Length > MaxTexto))
                    return "endpoint inválido";
            }

            foreach (var r in rotas)
            {
                if (r is null || !Texto(r.Caminho) || !Mudanca(r.Mudanca))
                    return "rota inválida";
            }

            foreach (var s in screenshots)
            {
                if (s is null || !Texto(s.Rota) || !UrlHttps(s.Url))
                    return "screenshot inválido";
            }

            return null;
        }

        private static bool Texto(string? valor) => !string.IsNullOrWhiteSpace(valor) && valor.Length <= MaxTexto;

        private static bool Mudanca(string? valor) => valor is "adicionado" or "alterado" or "removido";

        private static bool UrlHttps(string? url)
            => !string.IsNullOrWhiteSpace(url) && url.Length <= MaxUrl
               && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps;
    }
}
