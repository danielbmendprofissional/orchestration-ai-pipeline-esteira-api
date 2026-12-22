using Esteira.AcL.Email;
using Esteira.Application.Aguardando.Email;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Esteira.Application.Tests.Aguardando
{
    [Trait("Fatia", "E3b")]
    public class EnviadorDeEmailSmtpE3bTests
    {
        [Theory]
        [InlineData(null, null, "esteira@localhost")]
        [InlineData("", "", "esteira@localhost")]
        [InlineData("  ", "bot@x.com", "bot@x.com")]
        [InlineData("esteira@x.com", "bot@x.com", "esteira@x.com")]
        public void Remetente_vazio_ou_em_branco_cai_no_proximo_da_cadeia(string? remetente, string? usuario, string esperado)
            => EnviadorDeEmailSmtp.EscolherRemetente(new SmtpOptions { Remetente = remetente, Usuario = usuario }).Should().Be(esperado);

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public async Task Criterio20_sem_Smtp_Host_o_envio_e_recusado_sem_excecao(string? host)
        {
            var enviador = new EnviadorDeEmailSmtp(
                Options.Create(new SmtpOptions { Host = host, Remetente = "esteira@x.com" }),
                NullLogger<EnviadorDeEmailSmtp>.Instance);
            var email = new EmailMontado("[Esteira] a · b", "texto", "<p>html</p>", "https://x/aguardando#item=1");

            var resultado = await enviador.EnviarAsync("pessoa@x.com", email);

            resultado.IsSuccess.Should().BeFalse();
            resultado.Errors.Should().ContainSingle().Which.Code.Should().Be("email.smtp-nao-configurado");
        }
    }
}
