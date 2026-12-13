using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;

namespace Esteira.Domain.Tests.Entregas
{
    // E5.1: Fluxo.NotasGeradasEm (nulo = pendente se o hml já começou); preenchido uma vez, quando a primeira geração completa termina.
    [Trait("Fatia", "E5")]
    public class FluxoNotasE5Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);

        private static FluxoEntity Fluxo()
        {
            var app = AplicacaoEntity.Criar("App", "APP", 1, "g").Value;
            var quem = PessoaEntity.Criar("sub", "Fulano", "f@x.com", T0);
            var projeto = ProjetoEntity.Criar(0, 101, "g/p", "p", Stack.Dotnet);
            projeto.Id = 10;
            return EntregaEntity.Abrir(app, quem, [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)])], T0).Value.Fluxos[0];
        }

        [Fact, DisplayName("Fluxo novo não tem NotasGeradasEm")]
        public void NasceNulo() => Fluxo().NotasGeradasEm.Should().BeNull();

        [Fact, DisplayName("MarcarNotasGeradas grava a data uma vez; a segunda chamada mantém a primeira")]
        public void GravaUmaVez()
        {
            var f = Fluxo();

            f.MarcarNotasGeradas(T0).IsSuccess.Should().BeTrue();
            f.MarcarNotasGeradas(T0.AddHours(1)).IsSuccess.Should().BeTrue();

            f.NotasGeradasEm.Should().Be(T0);
        }
    }
}
