using Esteira.Application.Aplicacoes;
using Esteira.Domain.Entregas;

namespace Esteira.Application.Entregas.Queries.Obter
{
    // `Entrega:UrlDoAmbiente`: o endereço da aplicação por Ambiente, com `{dominio}`, `{app}` e `{ambiente}`,
    // no mesmo formato do `Review:UrlModelo`. Nulo quando ausente: a tela não mostra o link.
    public interface IUrlDosAmbientes
    {
        string? Modelo { get; }
    }

    public static class LinkDaAplicacao
    {
        // Só onde a Etapa já publicou. Em produção, "aguardando aprovação" é antes do deploy.
        public static string? Montar(string? modelo, string? caminhoDoProjeto, EtapaDoFluxo etapa, EstadoEtapa estado)
        {
            var publicada = estado == EstadoEtapa.Concluido || (estado == EstadoEtapa.AguardandoAprovacao && etapa != EtapaDoFluxo.Prd);
            var ambiente = etapa switch { EtapaDoFluxo.Qa => "qa", EtapaDoFluxo.Hml => "hml", EtapaDoFluxo.Prd => "production", _ => null };
            if (!publicada || ambiente is null || string.IsNullOrWhiteSpace(modelo) || string.IsNullOrWhiteSpace(caminhoDoProjeto))
                return null;

            var (dominio, app) = NomeDaApp.De(caminhoDoProjeto);
            var url = modelo.Trim()
                .Replace("{dominio}", dominio, StringComparison.Ordinal)
                .Replace("{app}", app, StringComparison.Ordinal)
                .Replace("{ambiente}", ambiente, StringComparison.Ordinal);

            if (url.Contains('{', StringComparison.Ordinal))
                return null;
            return Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.Host.Length > 0 ? url : null;
        }
    }
}
