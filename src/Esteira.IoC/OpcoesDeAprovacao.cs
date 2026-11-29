using Esteira.Application.Entregas;
using Microsoft.Extensions.Configuration;

namespace Esteira.IoC
{
    public sealed class OpcoesDeAprovacao(IConfiguration configuracao) : IOpcoesDeAprovacao
    {
        public bool E3Ligada => bool.TryParse(configuracao["Features:E3"], out var ligado) && ligado;
    }
}
