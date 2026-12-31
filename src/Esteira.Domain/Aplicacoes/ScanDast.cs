namespace Esteira.Domain.Aplicacoes
{
    // Escolha por Projeto do DAST (ADR-0031). Completo e Superficial diferem só no qa; em hml e produção o scan é sempre superficial.
    public enum ScanDast
    {
        Completo,
        Superficial,
        Desligado
    }
}
