namespace Esteira.Application.Entregas
{
    // Flag `Features:E3` (só `true` liga; ausente = desligado), lida da configuração a cada uso.
    public interface IOpcoesDeAprovacao
    {
        bool E3Ligada { get; }
    }
}
