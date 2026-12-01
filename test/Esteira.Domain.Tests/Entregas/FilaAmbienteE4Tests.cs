using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;

namespace Esteira.Domain.Tests.Entregas
{
    // E4.1 (critério 8): fila FIFO por Projeto×Ambiente quando o hml ou a produção está ocupado por outro Fluxo.
    [Trait("Fatia", "E4")]
    public class FilaAmbienteE4Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);

        private static OcupacaoAmbienteEntity Ocupada(long fluxoId, AmbienteDeploy ambiente = AmbienteDeploy.Hml)
            => OcupacaoAmbienteEntity.Reservar(null, 5, ambiente, fluxoId, T0).Value!;

        private static FilaAmbienteEntity Entrada(long id, long fluxoId, DateTime em, AmbienteDeploy ambiente = AmbienteDeploy.Hml)
        {
            var e = FilaAmbienteEntity.Entrar(Ocupada(99, ambiente), [], 5, ambiente, fluxoId, em).Value!;
            e.Id = id;
            return e;
        }

        [Theory, DisplayName("Critério 8: Ambiente ocupado por outro Fluxo -> o Fluxo entra na fila")]
        [InlineData(AmbienteDeploy.Hml)]
        [InlineData(AmbienteDeploy.Producao)]
        public void OcupadoEntraNaFila(AmbienteDeploy ambiente)
        {
            var r = FilaAmbienteEntity.Entrar(Ocupada(99, ambiente), [], 5, ambiente, 7, T0);

            r.IsSuccess.Should().BeTrue();
            (r.Value!.ProjetoId, r.Value.Ambiente, r.Value.FluxoId, r.Value.EntrouEm).Should().Be((5L, ambiente, 7L, T0));
        }

        [Fact, DisplayName("Critério 8: Ambiente livre ou já reservado pelo próprio Fluxo -> não entra na fila (valor nulo)")]
        public void LivreOuProprioNaoEntra()
        {
            FilaAmbienteEntity.Entrar(null, [], 5, AmbienteDeploy.Hml, 7, T0).Value.Should().BeNull();
            FilaAmbienteEntity.Entrar(Ocupada(7), [], 5, AmbienteDeploy.Hml, 7, T0).Value.Should().BeNull();
        }

        [Fact, DisplayName("Critério 8: entrar de novo na fila é idempotente (devolve a entrada existente)")]
        public void EntrarDeNovo()
        {
            var primeira = Entrada(1, 7, T0);

            var r = FilaAmbienteEntity.Entrar(Ocupada(99), [primeira], 5, AmbienteDeploy.Hml, 7, T0.AddMinutes(3));

            r.Value.Should().BeSameAs(primeira);
        }

        [Fact, DisplayName("Critério 8: qa não tem fila")]
        public void QaSemFila()
        {
            var r = FilaAmbienteEntity.Entrar(null, [], 5, AmbienteDeploy.Qa, 7, T0);

            r.IsSuccess.Should().BeFalse();
            r.Errors.Single().Code.Should().Be("fila.ambiente-invalido");
        }

        [Fact, DisplayName("Critério 8: o primeiro da fila é o que entrou antes (FIFO), com desempate pelo Id")]
        public void Fifo()
        {
            var a = Entrada(3, 30, T0.AddMinutes(2));
            var b = Entrada(2, 20, T0.AddMinutes(1));
            var c = Entrada(1, 10, T0.AddMinutes(1));

            FilaAmbienteEntity.Proximo([a, b, c]).Should().BeSameAs(c);
            FilaAmbienteEntity.Proximo([]).Should().BeNull();
        }

        [Fact, DisplayName("Critério 8: a posição na fila começa em 1 e segue a ordem FIFO; fora da fila é nula")]
        public void Posicao()
        {
            var a = Entrada(3, 30, T0.AddMinutes(2));
            var b = Entrada(2, 20, T0.AddMinutes(1));

            FilaAmbienteEntity.Posicao([a, b], 20).Should().Be(1);
            FilaAmbienteEntity.Posicao([a, b], 30).Should().Be(2);
            FilaAmbienteEntity.Posicao([a, b], 99).Should().BeNull();
        }
    }
}
