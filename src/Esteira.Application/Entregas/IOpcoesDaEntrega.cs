namespace Esteira.Application.Entregas
{
    // Flag `Features:E1b` (só `true` liga; ausente = desligado), lida da configuração a cada uso.
    public interface IOpcoesDaEntrega
    {
        bool E1bLigada { get; }
    }
}

namespace Esteira.Application.Entregas
{
    // Flag `Features:E4` (só `true` liga; ausente = desligado), lida da configuração a cada uso. Provisória até a E4.5 (que também
    // liga/desliga as rotas): aqui só decide se a abertura da Entrega recusa a `main` vermelha e dispara o Fluxo.
    public interface IOpcoesDaOrquestracao
    {
        bool E4Ligada { get; }
    }
}
