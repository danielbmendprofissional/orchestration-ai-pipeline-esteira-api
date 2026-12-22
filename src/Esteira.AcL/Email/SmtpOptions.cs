namespace Esteira.AcL.Email
{
    // Contrato de infra (docs/agents/infra-local.md): Smtp:Host/Port/Usuario/Senha/Remetente/UsarTls. Senha só em user-secrets.
    public sealed class SmtpOptions
    {
        public const string Secao = "Smtp";

        public string? Host { get; set; }
        public int Port { get; set; } = 25;
        public string? Usuario { get; set; }
        public string? Senha { get; set; }
        public string? Remetente { get; set; }
        public bool UsarTls { get; set; }
    }
}
