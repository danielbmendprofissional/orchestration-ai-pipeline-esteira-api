using Esteira.Application.Aguardando.Email;
using AwesomeAssertions;

namespace Esteira.Application.Tests.Aguardando
{
    [Trait("Fatia", "E3b")]
    public class MontadorDeEmailE3bTests
    {
        private const string Url = "https://esteira.exemplo.com";

        private static ItemParaEmail Item(string titulo = "Aprovar QA", string contexto = "Entrega da loja",
            string[]? evidencias = null, string id = "entrega:abc:qa") =>
            new(id, titulo, "ENT-12", contexto, evidencias ?? ["Cobertura 91%"], "Aprovador técnico");

        [Fact]
        public void Criterio17_valor_vindo_do_gitlab_ou_digitado_entra_escapado_no_html()
        {
            var item = Item(
                titulo: "<script>alert(1)</script>",
                contexto: "motivo \"x\" <img src=x onerror=alert(2)> & mais",
                evidencias: ["<b>negrito</b>"]);

            var email = MontadorDeEmail.Montar(item, Url);

            email.Html.Should().NotContain("<script>").And.NotContain("<img").And.NotContain("<b>negrito");
            email.Html.Should().Contain("&lt;script&gt;alert(1)&lt;/script&gt;");
            email.Html.Should().Contain("&lt;img src=x onerror=alert(2)&gt; &amp; mais");
            email.Html.Should().Contain("&lt;b&gt;negrito&lt;/b&gt;");
        }

        [Fact]
        public void Criterio17_texto_puro_leva_o_valor_sem_escape_de_html()
        {
            var email = MontadorDeEmail.Montar(Item(contexto: "a & b <c>"), Url);

            email.Texto.Should().Contain("a & b <c>");
        }

        [Fact]
        public void Criterio17_titulo_com_quebra_de_linha_nao_injeta_cabecalho_no_assunto()
        {
            var email = MontadorDeEmail.Montar(Item(titulo: "Aprovar\r\nBcc: x@y.com"), Url);

            email.Assunto.Should().NotContain("\r").And.NotContain("\n");
        }

        [Fact]
        public void Assunto_e_titulo_ponto_medio_referencia()
        {
            var email = MontadorDeEmail.Montar(Item(), Url);

            email.Assunto.Should().Be("[Esteira] Aprovar QA · ENT-12");
        }

        [Fact]
        public void Corpo_traz_papel_pedido_e_um_unico_link_para_o_item_sem_token()
        {
            var email = MontadorDeEmail.Montar(Item(id: "entrega:abc:qa"), Url + "/");
            var link = "https://esteira.exemplo.com/aguardando#item=entrega:abc:qa";

            email.Link.Should().Be(link);
            email.Texto.Should().Contain("Aprovador técnico").And.Contain("Cobertura 91%");
            email.Html.Should().Contain("Aprovador técnico");
            System.Text.RegularExpressions.Regex.Matches(email.Texto, "https?://").Should().HaveCount(1);
            System.Text.RegularExpressions.Regex.Matches(email.Html, "https?://").Should().HaveCount(1);
            email.Html.Should().NotContain("<button").And.NotContain("token");
        }
    }
}
