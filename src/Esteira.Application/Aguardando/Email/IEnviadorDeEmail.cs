using Esteira.Domain.Common.Resultados;

namespace Esteira.Application.Aguardando.Email
{
    // E-mail pronto para envio. O link é único e só abre a tela (o e-mail nunca decide nada).
    public sealed record EmailMontado(string Assunto, string Texto, string Html, string Link);

    // Porta de envio (E3b). Falhas viram Result, nunca exceção: email.smtp-nao-configurado (sem Smtp:Host) e email.falha-no-envio.
    public interface IEnviadorDeEmail
    {
        Task<Result> EnviarAsync(string destinatario, EmailMontado email, CancellationToken cancellationToken = default);
    }
}
