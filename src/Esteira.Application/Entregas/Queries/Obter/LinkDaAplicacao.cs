using Esteira.Application.Aplicacoes;
using Esteira.Domain.Aplicacoes;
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
            => AmbientePublicado(etapa, estado) switch
            {
                null => null,
                var a => Preencher(modelo, caminhoDoProjeto, Documentacao.NoCluster(a.Value))
            };

        // O Ambiente em que a Etapa já publicou; nulo antes disso.
        public static AmbienteDeploy? AmbientePublicado(EtapaDoFluxo etapa, EstadoEtapa estado)
        {
            var publicada = estado == EstadoEtapa.Concluido || (estado == EstadoEtapa.AguardandoAprovacao && etapa != EtapaDoFluxo.Prd);
            AmbienteDeploy? ambiente = etapa switch
            {
                EtapaDoFluxo.Qa => AmbienteDeploy.Qa,
                EtapaDoFluxo.Hml => AmbienteDeploy.Hml,
                EtapaDoFluxo.Prd => AmbienteDeploy.Producao,
                _ => null
            };
            return publicada ? ambiente : null;
        }

        // O modelo com `{dominio}`, `{app}` e `{ambiente}` preenchidos; só endereço https completo.
        public static string? Preencher(string? modelo, string? caminhoDoProjeto, string ambiente)
        {
            if (string.IsNullOrWhiteSpace(modelo) || string.IsNullOrWhiteSpace(caminhoDoProjeto))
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
