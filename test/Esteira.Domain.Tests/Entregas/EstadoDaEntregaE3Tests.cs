using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;

namespace Esteira.Domain.Tests.Entregas
{
    // E3.1 (critérios 3 e 5): Reprovada bloqueia a Entrega; prd aguardando-aprovacao é a vez do Publicador.
    [Trait("Fatia", "E3")]
    public class EstadoDaEntregaE3Tests
    {
        private static readonly DateTime T0 = new(2026, 11, 29, 10, 0, 0, DateTimeKind.Utc);
        private static readonly AplicacaoEntity App = AplicacaoEntity.Criar("App", "APP", 1, "g").Value;
        private static readonly PessoaEntity Quem = PessoaEntity.Criar("sub", "Fulano", "f@x.com", T0);
        private static readonly PessoaEntity Decisor = PessoaEntity.Criar("dec", "Decisor", "d@x.com", T0);

        private static FluxoEntity Fluxo()
        {
            var itens = new[] { new FluxoDaEntrega(ProjetoEntity.Criar(0, 101, "g/p1", "p1", Stack.Dotnet), true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)]) };
            return EntregaEntity.Abrir(App, Quem, itens, T0).Value.Fluxos[0];
        }

        private static FluxoEntity FluxoComPrdAguardando()
        {
            var fluxo = Fluxo();
            fluxo.Etapa(EtapaDoFluxo.Qa).Pular("p", "m", T0.AddMinutes(1));
            fluxo.Etapa(EtapaDoFluxo.Hml).Pular("p", "m", T0.AddMinutes(1));
            fluxo.AplicarAprovacao(T0.AddMinutes(1));
            return fluxo;
        }

        [Fact, DisplayName("Critério 3: Etapa reprovada -> bloqueada-ou-falha")]
        public void Reprovada()
        {
            var fluxo = Fluxo();
            var qa = fluxo.Etapa(EtapaDoFluxo.Qa);
            qa.IniciarExecucao(1, T0.AddMinutes(1));
            qa.AplicarStatusDaPipeline("success", T0.AddMinutes(2));
            qa.Reprovar(Decisor, "motivo com dez ou mais", T0.AddMinutes(3));

            var e = EstadoDaEntrega.Calcular(fluxo.Etapas);

            (e.Estado, e.VezDe).Should().Be((EstadoEntrega.BloqueadaOuFalha, null));
        }

        [Fact, DisplayName("Critério 5: prd aguardando-aprovacao sem confirmação -> aguardando-aprovacao, vez do Publicador")]
        public void VezDoPublicador()
        {
            var e = EstadoDaEntrega.Calcular(FluxoComPrdAguardando().Etapas);
            (e.Estado, e.VezDe).Should().Be((EstadoEntrega.AguardandoAprovacao, VezDe.Publicador));
        }

        [Fact, DisplayName("Critério 5: prd confirmada e ainda aguardando-aprovacao -> em-andamento")]
        public void ConfirmadaEmAndamento()
        {
            var fluxo = FluxoComPrdAguardando();
            fluxo.Etapa(EtapaDoFluxo.Prd).Confirmar(Decisor, 99, false, null, T0.AddMinutes(2));

            var e = EstadoDaEntrega.Calcular(fluxo.Etapas);

            (e.Estado, e.VezDe).Should().Be((EstadoEntrega.EmAndamento, null));
        }
    }
}
