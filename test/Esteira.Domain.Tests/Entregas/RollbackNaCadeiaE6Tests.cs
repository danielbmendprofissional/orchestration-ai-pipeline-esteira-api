using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Domain.Entregas;

namespace Esteira.Domain.Tests.Entregas
{
    // E6.4 (critério 13): o rollback seguinte da cadeia de "voltar a Entrega" que nunca chegou a rodar (a anterior falhou) vira `falhou`,
    // para o humano poder Reexecutar (tentativa + 1) sem que o Projeto fique preso em `pedido`.
    [Trait("Fatia", "E6")]
    public class RollbackNaCadeiaE6Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 18, 10, 0, 0, DateTimeKind.Utc);

        private static RollbackDoProjetoEntity Pedido()
            => RollbackDoProjetoEntity.Pedir(1, 2, 3, 4, new string('a', 40), "versão com problema em produção", "sub", "Fulano", T0).Value;

        [Fact, DisplayName("13: pedido que nunca rodou vira falhou pela cadeia, continua aberto e pode ser reexecutado (tentativa 2)")]
        public void PedidoViraFalhouNaCadeia()
        {
            var r = Pedido();

            r.CancelarNaCadeia().IsSuccess.Should().BeTrue();

            (r.Estado, r.Aberto).Should().Be((EstadoDoRollback.Falhou, true));
            r.Reexecutar().IsSuccess.Should().BeTrue();
            (r.Estado, r.Tentativa).Should().Be((EstadoDoRollback.Pedido, 2));
        }

        [Fact, DisplayName("13: cancelar pela cadeia é idempotente quando já falhou e recusado quando já executa ou concluiu")]
        public void IdempotenteERecusa()
        {
            var falhou = Pedido();
            falhou.CancelarNaCadeia();
            falhou.CancelarNaCadeia().IsSuccess.Should().BeTrue();

            var executando = Pedido();
            executando.Iniciar(T0);
            executando.CancelarNaCadeia().Errors[0].Code.Should().Be("rollback.transicao-invalida");
        }
    }
}
