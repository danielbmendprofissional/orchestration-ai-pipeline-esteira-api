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
        [InlineData(null, null, null)]
        [InlineData("", "", null)]
        [InlineData("  ", "bot@x.com", "bot@x.com")]
        [InlineData("esteira@x.com", "bot@x.com", "esteira@x.com")]
        [InlineData(null, "apikey", null)]
        [InlineData("nao-e-email", "apikey", null)]
        public void Remetente_so_vale_se_for_endereco(string? remetente, string? usuario, string? esperado)
            => EnviadorDeEmailSmtp.EscolherRemetente(new SmtpOptions { Remetente = remetente, Usuario = usuario }).Should().Be(esperado);

        [Fact]
        public async Task Criterio20_sem_remetente_valido_o_envio_e_recusado_como_nao_configurado()
        {
            var enviador = new EnviadorDeEmailSmtp(
                Options.Create(new SmtpOptions { Host = "smtp.invalido", Usuario = "apikey" }),
                NullLogger<EnviadorDeEmailSmtp>.Instance);
            var email = new EmailMontado("[Esteira] a · b", "texto", "<p>html</p>", "https://x/aguardando#item=1");

            var resultado = await enviador.EnviarAsync("pessoa@x.com", email);

            resultado.Errors.Should().ContainSingle().Which.Code.Should().Be("email.smtp-nao-configurado");
        }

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
