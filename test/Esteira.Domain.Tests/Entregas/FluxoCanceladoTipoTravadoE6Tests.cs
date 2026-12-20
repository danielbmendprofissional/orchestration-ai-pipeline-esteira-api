using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;

namespace Esteira.Domain.Tests.Entregas
{
    // E6 (critério 18): Fluxo cancelado nunca recebe decisão nova, inclusive a troca do tipo da mudança.
    [Trait("Fatia", "E6")]
    public class FluxoCanceladoTipoTravadoE6Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 18, 10, 0, 0, DateTimeKind.Utc);

        private static FluxoEntity Fluxo()
        {
            var app = AplicacaoEntity.Criar("App", "APP", 1, "g").Value;
            var quem = PessoaEntity.Criar("sub", "Fulano", "f@x.com", T0);
            var projeto = ProjetoEntity.Criar(0, 101, "g/p", "p", Stack.Dotnet);
            projeto.Id = 10;
            var f = EntregaEntity.Abrir(app, quem, [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)])], T0).Value.Fluxos[0];
            f.Id = 1;
            return f;
        }

        [Fact, DisplayName("18: Fluxo cancelado tem o tipo travado e AlterarTipoDaMudanca é recusado")]
        public void CanceladoTravaOTipo()
        {
            var f = Fluxo();
            f.Cancelar(DestinoDoCodigo.Absorver, "o negócio não quer mais", "sub", "Fulano", T0.AddMinutes(1)).IsSuccess.Should().BeTrue();

            f.TipoTravado.Should().BeTrue();
            var r = f.AlterarTipoDaMudanca(TipoMudanca.Major);
            r.IsSuccess.Should().BeFalse();
            r.Errors[0].Code.Should().Be("fluxo.tipo-travado");
            f.TipoMudanca.Should().Be(TipoMudanca.Minor);
        }
    }
}
