using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;

namespace Esteira.Domain.Tests.Aplicacoes
{
    // A1b.2 (critérios 1 a 5): segredo na chave/valor do Destino e limites de tamanho das entidades do cadastro.
    [Trait("Fatia", "A1b")]
    public class CadastroEndurecimentoA1bTests
    {
        private const string Segredo = "CONTEUDO-SECRETO";

        private static Dictionary<string, string> Cfg(string chave, string valor) => new() { [chave] = valor };

        private static Result<DestinoEntity> Criar(IDictionary<string, string> cfg, string nome = "k8s", int ordem = 0)
            => DestinoEntity.Criar(1, AmbienteDeploy.Hml, nome, cfg, ordem);

        [Theory, DisplayName("Critério 1: chave com índice novo de segredo é recusada, sem diferenciar caixa, citando só a chave")]
        [InlineData("DB_PWD")]
        [InlineData("passwd")]
        [InlineData("AUTH_HEADER")]
        [InlineData("Bearer")]
        [InlineData("PRIVATE_URL")]
        [InlineData("my_cookie")]
        [InlineData("TLS_CERT")]
        [InlineData("AUTHOR")]
        [InlineData("KEYCLOAK_REALM")]
        public void ChaveNova(string chave)
        {
            var r = Criar(Cfg(chave, "valor-neutro"));

            var erro = r.Errors.Should().ContainSingle().Subject;
            erro.Code.Should().Be("destino.configuracao-com-segredo");
            erro.Message.Should().Contain(chave).And.NotContain("valor-neutro");
        }

        public static TheoryData<string> ValoresSecretos => new()
        {
            "postgres://usuario:senha123@host:5432/db", // betterleaks:allow
            "eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxIn0.assinatura_x-y",
            "glpat-abcdefghij0123456789", // betterleaks:allow
            "ghp_abcdefghij0123456789",
            "gho_abcdefghij0123456789",
            "ghs_abcdefghij0123456789",
            "AKIAIOSFODNN7EXAMPLE",
            "xoxb-1234-abcd",
            "xoxp-1234-abcd",
            "-----BEGIN RSA PRIVATE KEY-----\nMIIE...\n-----END RSA PRIVATE KEY-----", // betterleaks:allow
            "-----BEGIN PRIVATE KEY-----"
        };

        [Theory, DisplayName("Critério 2: valor com cara de segredo é recusado citando só a chave, nunca o valor")]
        [MemberData(nameof(ValoresSecretos))]
        public void ValorSecreto(string valor)
        {
            var r = Criar(Cfg("DESTINO_X", valor));

            var erro = r.Errors.Should().ContainSingle().Subject;
            erro.Code.Should().Be("destino.configuracao-com-segredo");
            erro.Message.Should().Contain("DESTINO_X").And.NotContain(valor);
        }

        [Fact, DisplayName("Critério 2: Alterar também confere o valor e nada muda na recusa")]
        public void ValorSecreto_Alterar()
        {
            var d = Criar(Cfg("A", "b")).Value;

            var r = d.Alterar("novo", Cfg("URL", "https://u:p@host/x"), 3);

            r.Errors.Should().ContainSingle().Which.Code.Should().Be("destino.configuracao-com-segredo");
            d.Nome.Should().Be("k8s");
            d.Configuracao.Should().ContainKey("A");
        }

        [Theory, DisplayName("Critério 3: valores vizinhos e neutros continuam aceitos")]
        [InlineData("hml")]
        [InlineData("https://app.exemplo.com/api")]
        [InlineData("https://app.exemplo.com:8080/api")]
        [InlineData("host.com/a@b")]
        [InlineData("eyJabc")]
        [InlineData("eyJabc.def")]
        [InlineData("glpat")]
        [InlineData("ghx_abcdefghij0123456789")]
        [InlineData("AKIA123")]
        [InlineData("AKIAIOSFODNN7EXAMP")]
        [InlineData("xoxa-1234")]
        [InlineData("-----BEGIN CERTIFICATE-----")]
        public void ValorNeutro(string valor)
        {
            Criar(Cfg("KUBE_CONTEXT", valor)).IsSuccess.Should().BeTrue();
        }

        [Fact, DisplayName("Critério 4: nome do Destino com 100 é aceito, com 101 é destino.nome-grande")]
        public void NomeDestino()
        {
            Criar(Cfg("A", "b"), new string('n', DestinoEntity.MaxNome)).IsSuccess.Should().BeTrue();

            var r = Criar(Cfg("A", "b"), new string('n', DestinoEntity.MaxNome + 1));

            r.Errors.Should().ContainSingle().Which.Code.Should().Be("destino.nome-grande");
        }

        [Fact, DisplayName("Critério 4: Alterar recusa nome grande")]
        public void NomeDestino_Alterar()
        {
            var d = Criar(Cfg("A", "b")).Value;

            d.Alterar(new string('n', 101), Cfg("A", "b"), 0).Errors.Should().ContainSingle().Which.Code.Should().Be("destino.nome-grande");
        }

        [Fact, DisplayName("Critério 5: 30 chaves é aceito, 31 é destino.configuracao-grande")]
        public void QuantidadeDeChaves()
        {
            static Dictionary<string, string> Com(int n) => Enumerable.Range(0, n).ToDictionary(i => $"CHAVE_{i}", _ => "v");

            Criar(Com(DestinoEntity.MaxChavesConfiguracao)).IsSuccess.Should().BeTrue();
            Criar(Com(DestinoEntity.MaxChavesConfiguracao + 1)).Errors.Should().ContainSingle().Which.Code.Should().Be("destino.configuracao-grande");
        }

        [Fact, DisplayName("Critério 5: chave com 64 é aceita, com 65 é destino.configuracao-grande")]
        public void TamanhoDaChave()
        {
            Criar(Cfg(new string('C', DestinoEntity.MaxChave), "v")).IsSuccess.Should().BeTrue();
            Criar(Cfg(new string('C', DestinoEntity.MaxChave + 1), "v")).Errors.Should().ContainSingle().Which.Code.Should().Be("destino.configuracao-grande");
        }

        [Fact, DisplayName("Critério 5: valor com 512 é aceito, com 513 é destino.configuracao-grande")]
        public void TamanhoDoValor()
        {
            Criar(Cfg("A", new string('v', DestinoEntity.MaxValor))).IsSuccess.Should().BeTrue();
            Criar(Cfg("A", new string('v', DestinoEntity.MaxValor + 1))).Errors.Should().ContainSingle().Which.Code.Should().Be("destino.configuracao-grande");
        }

        [Theory, DisplayName("Critério 5: ordem de 0 a 1000 é aceita, fora disso é destino.configuracao-grande")]
        [InlineData(0, true)]
        [InlineData(1000, true)]
        [InlineData(-1, false)]
        [InlineData(1001, false)]
        public void Ordem(int ordem, bool aceita)
        {
            var r = Criar(Cfg("A", "b"), ordem: ordem);

            r.IsSuccess.Should().Be(aceita);
            if (!aceita)
                r.Errors.Should().ContainSingle().Which.Code.Should().Be("destino.configuracao-grande");
        }

        [Fact, DisplayName("Critério 5: Alterar recusa ordem fora da faixa")]
        public void Ordem_Alterar()
        {
            var d = Criar(Cfg("A", "b")).Value;

            d.Alterar("x", Cfg("A", "b"), 1001).Errors.Should().ContainSingle().Which.Code.Should().Be("destino.configuracao-grande");
        }

        [Fact, DisplayName("Critério 4: nome da Aplicação com 120 é aceito, com 121 é aplicacao.nome-grande")]
        public void NomeAplicacao()
        {
            AplicacaoEntity.Criar(new string('n', 120), "VLT", 1, "g").IsSuccess.Should().BeTrue();

            AplicacaoEntity.Criar(new string('n', 121), "VLT", 1, "g").Errors.Should().ContainSingle().Which.Code.Should().Be("aplicacao.nome-grande");
        }

        [Fact, DisplayName("Critério 4: sigla com 20 é aceita, com 21 é aplicacao.sigla-grande")]
        public void SiglaAplicacao()
        {
            AplicacaoEntity.Criar("N", new string('s', 20), 1, "g").IsSuccess.Should().BeTrue();

            AplicacaoEntity.Criar("N", new string('s', 21), 1, "g").Errors.Should().ContainSingle().Which.Code.Should().Be("aplicacao.sigla-grande");
        }

        [Fact, DisplayName("Critério 4: Alterar recusa nome e sigla grandes")]
        public void Aplicacao_Alterar()
        {
            var a = AplicacaoEntity.Criar("N", "VLT", 1, "g").Value;

            a.Alterar(new string('n', 121), "VLT", true).Errors.Should().ContainSingle().Which.Code.Should().Be("aplicacao.nome-grande");
            a.Alterar("N", new string('s', 21), true).Errors.Should().ContainSingle().Which.Code.Should().Be("aplicacao.sigla-grande");
            a.Nome.Should().Be("N");
        }

        [Fact, DisplayName("Critério 4: usuário do papel com 100 é aceito; com 101 a entidade recusa (o 422 é do validator do command)")]
        public void UsuarioDoPapel()
        {
            PapelAplicacaoEntity.Criar(1, new string('u', 100), PapelAplicacao.Analista).Should().NotBeNull();

            var act = () => PapelAplicacaoEntity.Criar(1, new string('u', 101), PapelAplicacao.Analista);

            act.Should().Throw<ArgumentException>();
        }
    }
}
