using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;

namespace Esteira.Domain.Tests.Entregas
{
    // E7.2 (critério 17): a Nota travada pela decisão da Liberação não aceita editar nem regenerar (409 nota.travada).
    [Trait("Fatia", "E7")]
    public class NotaTravadaPelaDecisaoE7Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc);

        private static NotaDeEntregaEntity Nota() => NotaDeEntregaEntity.Criar(1, "B2", "Titulo", "Texto", T0).Value;

        [Fact, DisplayName("17: Nota travada recusa editar com 409 nota.travada e não muda nada")]
        public void EditarTravada()
        {
            var nota = Nota();
            nota.Travar(T0);

            var r = nota.Editar("Outro texto", "sub", "Fulano", T0);

            r.IsSuccess.Should().BeFalse();
            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("nota.travada", TipoErro.Conflict));
            (nota.Texto, nota.Versao, nota.Origem).Should().Be(("Texto", 1, OrigemDaNota.Gerada));
        }

        [Fact, DisplayName("17: Nota travada recusa regenerar com 409 nota.travada e não muda nada")]
        public void RegenerarTravada()
        {
            var nota = Nota();
            nota.Travar(T0);

            var r = nota.Regenerar("Novo", "Novo texto");

            r.IsSuccess.Should().BeFalse();
            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("nota.travada", TipoErro.Conflict));
            (nota.Titulo, nota.Versao).Should().Be(("Titulo", 1));
        }

        [Fact, DisplayName("17: Nota não travada continua editável e regenerável")]
        public void NaoTravada()
        {
            var nota = Nota();

            nota.Editar("Outro texto", "sub", "Fulano", T0).IsSuccess.Should().BeTrue();
            nota.Regenerar("Titulo", "Texto").IsSuccess.Should().BeTrue();
        }
    }

    // E7.2 (critérios 4 e 5, parte de domínio): decidir a Fatia, a Ação com dependência e o encerramento da Entrega sem seleção.
    [Trait("Fatia", "E7")]
    public class LiberacaoDecididaE7Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc);

        [Fact, DisplayName("4: Decidir leva a Fatia aguardando a liberando, com quem decidiu e quando")]
        public void Decidir()
        {
            var l = LiberacaoDaFatiaEntity.Criar(7, 30, "B2", semFlag: false, T0);

            var r = l.Decidir("sub-9", "Beto", T0.AddHours(1));

            r.IsSuccess.Should().BeTrue();
            (l.Estado, l.DecididaEm, l.DecididaPorSub, l.DecididaPorNome).Should().Be((EstadoLiberacao.Liberando, (DateTime?)T0.AddHours(1), "sub-9", "Beto"));
        }

        [Theory, DisplayName("7: só a Fatia aguardando e com flag é decidida; as demais viram 422 liberacao.fatia-invalida")]
        [InlineData(true)]   // sem flag (liberada)
        [InlineData(false)]  // já liberando
        public void DecidirInvalida(bool semFlag)
        {
            var l = LiberacaoDaFatiaEntity.Criar(7, 30, "B2", semFlag, T0);
            if (!semFlag)
                l.Decidir("sub-1", "A", T0);

            var r = l.Decidir("sub-9", "Beto", T0.AddHours(1));

            r.IsSuccess.Should().BeFalse();
            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("liberacao.fatia-invalida", TipoErro.Failure));
        }

        [Fact, DisplayName("4: a Ação do Projeto dependente guarda a Ação de que depende")]
        public void AcaoDependente()
        {
            var r = Esteira.Domain.Fatias.AcaoBotEntity.CriarDeFluxo(
                3, 11, 7, Esteira.Domain.Fatias.TipoAcaoBot.Liberar, Esteira.Domain.Aplicacoes.AmbienteDeploy.Producao, 0, 5, T0,
                comentario: "B2", dependeDeAcaoId: 99);

            r.IsSuccess.Should().BeTrue();
            r.Value.DependeDeAcaoId.Should().Be(99);
        }
    }
}
