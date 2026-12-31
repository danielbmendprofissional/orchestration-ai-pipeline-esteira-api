using Esteira.Application.Entregas;
using Microsoft.Extensions.Configuration;

namespace Esteira.IoC
{
    public sealed class OpcoesDaEntrega(IConfiguration configuracao) : IOpcoesDaEntrega
    {
        public bool E1bLigada => bool.TryParse(configuracao["Features:E1b"], out var ligado) && ligado;

        public bool E1aLigada => bool.TryParse(configuracao["Features:E1a"], out var ligado) && ligado;

        // E8 só vale com E4, E7, E7b, E1a e P1 também ligadas (spec 13, "flag").
        public bool E8Ligada => new[] { "E4", "E7", "E7b", "E1a", "P1", "E8" }
            .All(f => bool.TryParse(configuracao[$"Features:{f}"], out var ligado) && ligado);

        // E8b só vale com A1 e E8 (que já exige E4, E7, E7b, E1a e P1) também ligadas (spec 14, "flag").
        public bool E8bLigada => E8Ligada && new[] { "A1", "E8b" }
            .All(f => bool.TryParse(configuracao[$"Features:{f}"], out var ligado) && ligado);

        public int IntervaloDoLembreteDeLimpezaMinutos => int.TryParse(configuracao["Limpeza:IntervaloDoLembreteMinutos"], out var m) && m > 0 ? m : 360;
    }
}

namespace Esteira.IoC
{
    public sealed class UrlDoGitLab(IConfiguration configuracao) : Esteira.Application.Entregas.Queries.Obter.IUrlDoGitLab
    {
        public string? Base => configuracao["GitLab:Url"];
    }

    public sealed class UrlDaDocumentacao(IConfiguration configuracao) : Esteira.Application.Aplicacoes.IUrlDaDocumentacao
    {
        public string? Modelo => configuracao["Entrega:UrlDaDocumentacao"];
    }

    public sealed class UrlDosAmbientes(IConfiguration configuracao) : Esteira.Application.Entregas.Queries.Obter.IUrlDosAmbientes
    {
        public string? Modelo => configuracao["Entrega:UrlDoAmbiente"];
    }
}
