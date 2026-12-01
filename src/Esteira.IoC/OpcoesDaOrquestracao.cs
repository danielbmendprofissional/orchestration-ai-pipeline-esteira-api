using Esteira.Application.Entregas;
using Microsoft.Extensions.Configuration;

namespace Esteira.IoC
{
    public sealed class OpcoesDaOrquestracao(IConfiguration configuracao) : IOpcoesDaOrquestracao
    {
        public bool E4Ligada => bool.TryParse(configuracao["Features:E4"], out var ligado) && ligado;
    }
}
