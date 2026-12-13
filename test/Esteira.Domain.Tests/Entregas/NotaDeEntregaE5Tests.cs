using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;

namespace Esteira.Domain.Tests.Entregas
{
    // E5.1 (critérios 9 e 10, parte de domínio): Nota de entrega por Fluxo e Fatia; texto 1..4000; Versao como token de concorrência.
    [Trait("Fatia", "E5")]
    public class NotaDeEntregaE5Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);

        private static NotaDeEntregaEntity Nota(string texto = "Texto montado")
            => NotaDeEntregaEntity.Criar(7, "b2", "Titulo da fatia", texto, T0).Value;

        [Fact, DisplayName("Criar: código em maiúsculo, Origem gerada, Versao 1, sem edição")]
        public void Criar()
        {
            var n = Nota();

            n.FluxoId.Should().Be(7);
            n.CodigoFatia.Should().Be("B2");
            n.Origem.Should().Be(OrigemDaNota.Gerada);
            n.GeradaEm.Should().Be(T0);
            n.Versao.Should().Be(1);
            n.EditadaEm.Should().BeNull();
            n.EditadaPorSub.Should().BeNull();
            n.EditadaPorNome.Should().BeNull();
        }

        [Theory, DisplayName("Criar: título vazio ou > 200, texto vazio ou > 4000, código vazio são recusados")]
        [InlineData("B2", "", "t")]
        [InlineData("B2", "tit", "")]
        [InlineData("", "tit", "t")]
        public void CriarInvalido(string codigo, string titulo, string texto)
            => NotaDeEntregaEntity.Criar(7, codigo, titulo, texto, T0).IsSuccess.Should().BeFalse();

        [Fact, DisplayName("Criar: título 201 e texto 4001 caracteres são recusados; 200 e 4000 passam")]
        public void CriarLimites()
        {
            NotaDeEntregaEntity.Criar(7, "B2", new string('a', 201), "t", T0).IsSuccess.Should().BeFalse();
            NotaDeEntregaEntity.Criar(7, "B2", "t", new string('a', 4001), T0).IsSuccess.Should().BeFalse();
            NotaDeEntregaEntity.Criar(7, "B2", new string('a', 200), new string('a', 4000), T0).IsSuccess.Should().BeTrue();
        }

        [Fact, DisplayName("Critério 9: Editar grava o texto, Origem editada, quem e quando, Versao + 1")]
        public void Editar()
        {
            var n = Nota();
            var em = T0.AddMinutes(5);

            var r = n.Editar("Novo texto", "sub-1", "Fulano", em);

            r.IsSuccess.Should().BeTrue();
            n.Texto.Should().Be("Novo texto");
            n.Origem.Should().Be(OrigemDaNota.Editada);
            n.EditadaPorSub.Should().Be("sub-1");
            n.EditadaPorNome.Should().Be("Fulano");
            n.EditadaEm.Should().Be(em);
            n.Versao.Should().Be(2);
        }

        [Theory, DisplayName("Critério 9: texto vazio, só espaços ou > 4000 -> notas.texto-invalido (Validation) e nada muda")]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData(null)]
        public void EditarTextoInvalido(string? texto)
        {
            var n = Nota();

            var r = n.Editar(texto!, "s", "N", T0);

            r.IsSuccess.Should().BeFalse();
            r.Errors[0].Code.Should().Be("notas.texto-invalido");
            r.Errors[0].Type.Should().Be(TipoErro.Validation);
            n.Texto.Should().Be("Texto montado");
            n.Versao.Should().Be(1);
            n.Origem.Should().Be(OrigemDaNota.Gerada);
        }

        [Fact, DisplayName("Critério 9: 4001 caracteres recusa; 4000 aceita")]
        public void EditarLimite()
        {
            var n = Nota();

            var r = n.Editar(new string('a', 4001), "s", "N", T0);
            r.Errors[0].Code.Should().Be("notas.texto-invalido");
            n.Versao.Should().Be(1);

            n.Editar(new string('a', 4000), "s", "N", T0).IsSuccess.Should().BeTrue();
            n.Versao.Should().Be(2);
        }

        [Fact, DisplayName("Critério 10: Regenerar volta ao texto montado, Origem gerada, limpa a edição e soma 1 na Versao")]
        public void Regenerar()
        {
            var n = Nota();
            n.Editar("Editado", "s", "N", T0.AddMinutes(1));

            var r = n.Regenerar("Titulo da fatia", "Texto montado");

            r.IsSuccess.Should().BeTrue();
            n.Texto.Should().Be("Texto montado");
            n.Origem.Should().Be(OrigemDaNota.Gerada);
            n.EditadaEm.Should().BeNull();
            n.EditadaPorSub.Should().BeNull();
            n.EditadaPorNome.Should().BeNull();
            n.Versao.Should().Be(3);
        }

        [Fact, DisplayName("Regenerar com texto montado inválido é recusado e nada muda")]
        public void RegenerarInvalido()
        {
            var n = Nota();

            n.Regenerar("t", "").IsSuccess.Should().BeFalse();
            n.Versao.Should().Be(1);
        }
    }
}
