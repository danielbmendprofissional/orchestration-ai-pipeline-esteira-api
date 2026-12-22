using Esteira.Application.Aguardando.Email;
using Esteira.Domain.Common.Resultados;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MimeKit;

namespace Esteira.AcL.Email
{
    // Adaptador SMTP (MailKit) da porta IEnviadorDeEmail. Nunca lança: sem Smtp:Host recusa; erro de envio vira resultado.
    // Senha, destinatário e corpo nunca entram em log.
    public sealed class EnviadorDeEmailSmtp(IOptions<SmtpOptions> opcoes, ILogger<EnviadorDeEmailSmtp> log) : IEnviadorDeEmail
    {
        private static readonly Erro NaoConfigurado = new(
            "email.smtp-nao-configurado", "O envio de e-mail não está configurado (Smtp:Host ausente).", TipoErro.Failure);

        private static readonly Erro Falhou = new(
            "email.falha-no-envio", "Não foi possível enviar o e-mail agora.", TipoErro.Unavailable);

        // `Smtp:Remetente` vazio (variável de ambiente em branco) cai no usuário e, sem ele, no padrão; não chega ao Parse.
        public static string EscolherRemetente(SmtpOptions o)
            => !string.IsNullOrWhiteSpace(o.Remetente) ? o.Remetente : !string.IsNullOrWhiteSpace(o.Usuario) ? o.Usuario : "esteira@localhost";

        public async Task<Result> EnviarAsync(string destinatario, EmailMontado email, CancellationToken cancellationToken = default)
        {
            var o = opcoes.Value;
            if (string.IsNullOrWhiteSpace(o.Host))
                return Result.Falha(NaoConfigurado);

            try
            {
                var mensagem = new MimeMessage();
                mensagem.From.Add(MailboxAddress.Parse(EscolherRemetente(o)));
                mensagem.To.Add(MailboxAddress.Parse(destinatario));
                mensagem.Subject = email.Assunto;
                mensagem.Body = new BodyBuilder { TextBody = email.Texto, HtmlBody = email.Html }.ToMessageBody();

                using var cliente = new SmtpClient();
                await cliente.ConnectAsync(o.Host, o.Port, o.UsarTls ? SecureSocketOptions.StartTls : SecureSocketOptions.None, cancellationToken);
                if (!string.IsNullOrEmpty(o.Usuario))
                    await cliente.AuthenticateAsync(o.Usuario, o.Senha ?? string.Empty, cancellationToken);
                await cliente.SendAsync(mensagem, cancellationToken);
                await cliente.DisconnectAsync(true, cancellationToken);
                return Result.Sucesso();
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                log.LogWarning("Falha ao enviar e-mail por SMTP: {Tipo}", ex.GetType().Name);
                return Result.Falha(Falhou);
            }
        }
    }
}
