using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;

namespace Esteira.Domain.Tests.Entregas
{
    // E6 (revisão): o Fluxo REVERTIDO é terminal; a ocupação da produção (e do hml) não pode ficar presa a ele, mesmo com a prd `falhou`.
    [Trait("Fatia", "E6")]
    public class FluxoRevertidoLiberaOcupacaoE6Tests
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

        [Fact, DisplayName("Fluxo revertido com a prd falhou libera a ocupação da produção e do hml")]
        public void RevertidoComPrdFalhouLibera()
        {
            var fluxo = Fluxo();
            fluxo.Etapa(EtapaDoFluxo.Prd).IniciarExecucao(1, T0.AddMinutes(1));
            fluxo.Etapa(EtapaDoFluxo.Prd).AplicarStatusDaPipeline("failed", T0.AddMinutes(2));
            fluxo.DeveLiberarOcupacao(AmbienteDeploy.Producao, false).Should().BeFalse("falhou mantém a ocupação enquanto não há rollback");

            fluxo.RegistrarReversao(5, T0.AddMinutes(3)).IsSuccess.Should().BeTrue();

            fluxo.DeveLiberarOcupacao(AmbienteDeploy.Producao, false).Should().BeTrue();
            fluxo.DeveLiberarOcupacao(AmbienteDeploy.Hml, false).Should().BeTrue();
        }
    }
}
