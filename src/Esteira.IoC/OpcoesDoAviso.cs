using Esteira.Application.Aguardando.Email;
using Microsoft.Extensions.Configuration;

namespace Esteira.IoC
{
    // E3b: `Features:E3b` só vale com E3, E3c e P1 também ligadas (spec 17, "flag"). Chaves sem segredo: Aviso:IntervaloMinutos, Aviso:Tentativas, Esteira:UrlPublica.
    public sealed class OpcoesDoAviso(IConfiguration configuracao) : IOpcoesDoAviso
    {
        public bool Ligada => new[] { "P1", "E3", "E3c", "E3b" }
            .All(f => bool.TryParse(configuracao[$"Features:{f}"], out var ligado) && ligado);

        public int IntervaloMinutos => int.TryParse(configuracao["Aviso:IntervaloMinutos"], out var m) && m > 0 ? m : 5;

        public int Tentativas => int.TryParse(configuracao["Aviso:Tentativas"], out var t) && t > 0 ? t : 3;

        public string? UrlPublica => configuracao["Esteira:UrlPublica"];
    }
}
