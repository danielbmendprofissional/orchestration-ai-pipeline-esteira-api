using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;

namespace Esteira.Domain.Tests.Entregas
{
    // E6.1 (spec 11, "Dados" e "Backend"): campos e regras do Cancelamento no Fluxo e na Entrega; Fluxo cancelado fora dos cálculos.
    [Trait("Fatia", "E6")]
    public class FluxoCancelamentoE6Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 18, 10, 0, 0, DateTimeKind.Utc);
        private static readonly string Motivo = "o negócio não quer mais";
        private static readonly AplicacaoEntity App = AplicacaoEntity.Criar("App", "APP", 1, "g").Value;
        private static readonly PessoaEntity Quem = PessoaEntity.Criar("sub", "Fulano", "f@x.com", T0);

        private static FluxoEntity Fluxo(long id = 1, long projetoId = 10)
        {
            var projeto = ProjetoEntity.Criar(0, 101, "g/p", "p", Stack.Dotnet);
            projeto.Id = projetoId;
            var itens = new[] { new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)]) };
            var f = EntregaEntity.Abrir(App, Quem, itens, T0).Value.Fluxos[0];
            f.Id = id;
            return f;
        }

        private static void PrdExecutando(FluxoEntity f) => f.Etapa(EtapaDoFluxo.Prd).IniciarExecucao(1, T0.AddMinutes(1));

        private static void PrdConcluida(FluxoEntity f)
        {
            PrdExecutando(f);
            f.Etapa(EtapaDoFluxo.Prd).AplicarStatusDaPipeline("success", T0.AddMinutes(2));
        }

        [Fact, DisplayName("Cancelar grava, juntos, CanceladoEm, quem, motivo e destino; o Fluxo fica Cancelado")]
        public void CancelarGrava()
        {
            var fluxo = Fluxo();

            fluxo.Cancelar(DestinoDoCodigo.Reverter, Motivo, "sub-1", "Beltrana", T0.AddMinutes(5)).IsSuccess.Should().BeTrue();

            fluxo.Cancelado.Should().BeTrue();
            (fluxo.CanceladoEm, fluxo.CanceladoPorSub, fluxo.CanceladoPorNome, fluxo.MotivoCancelamento, fluxo.DestinoDoCodigo)
                .Should().Be((T0.AddMinutes(5), "sub-1", "Beltrana", Motivo, DestinoDoCodigo.Reverter));
        }

        [Fact, DisplayName("Cancelar uma vez só: o segundo pedido é recusado e não muda os dados")]
        public void CancelarUmaVez()
        {
            var fluxo = Fluxo();
            fluxo.Cancelar(DestinoDoCodigo.Absorver, Motivo, "sub-1", "Beltrana", T0.AddMinutes(5));

            var r = fluxo.Cancelar(DestinoDoCodigo.Reverter, Motivo, "sub-2", "Outro", T0.AddMinutes(9));

            r.IsSuccess.Should().BeFalse();
            r.Errors[0].Code.Should().Be("cancelamento.fluxo-invalido");
            (fluxo.CanceladoPorSub, fluxo.DestinoDoCodigo).Should().Be(("sub-1", DestinoDoCodigo.Absorver));
        }

        [Fact, DisplayName("Fluxo com a prd concluida não é cancelável (o caminho é Rollback)")]
        public void PrdConcluidaNaoCancela()
        {
            var fluxo = Fluxo();
            PrdConcluida(fluxo);

            var r = fluxo.Cancelar(DestinoDoCodigo.Absorver, Motivo, "s", "n", T0.AddMinutes(5));

            r.Errors[0].Code.Should().Be("cancelamento.fluxo-invalido");
            fluxo.Cancelado.Should().BeFalse();
        }

        [Fact, DisplayName("Fluxo com a prd em execução recusa: espera terminar ou falhar")]
        public void PrdExecutandoRecusa()
        {
            var fluxo = Fluxo();
            PrdExecutando(fluxo);

            var r = fluxo.Cancelar(DestinoDoCodigo.Absorver, Motivo, "s", "n", T0.AddMinutes(5));

            r.Errors[0].Code.Should().Be("cancelamento.fluxo-invalido");
            fluxo.Cancelado.Should().BeFalse();
        }

        [Fact, DisplayName("Fluxo com a prd falhou (versão já reservada) continua cancelável")]
        public void PrdFalhouComVersaoCancela()
        {
            var fluxo = Fluxo();
            fluxo.AtribuirVersao(VersaoPublicada.Criar("1.4.0").Value);
            PrdExecutando(fluxo);
            fluxo.Etapa(EtapaDoFluxo.Prd).AplicarStatusDaPipeline("failed", T0.AddMinutes(2));

            var r = fluxo.Cancelar(DestinoDoCodigo.Absorver, Motivo, "s", "n", T0.AddMinutes(5));

            r.IsSuccess.Should().BeTrue();
            fluxo.Cancelado.Should().BeTrue();
        }

        [Fact, DisplayName("Fluxo Superado não é cancelável")]
        public void SuperadoNaoCancela()
        {
            var fluxo = Fluxo();
            fluxo.Superar(9, T0.AddMinutes(1));

            fluxo.Cancelar(DestinoDoCodigo.Absorver, Motivo, "s", "n", T0.AddMinutes(5)).Errors[0].Code.Should().Be("cancelamento.fluxo-invalido");
        }

        [Theory, DisplayName("Motivo fora de 10 a 2000 caracteres é recusado")]
        [InlineData("curto")]
        [InlineData("         ")]
        public void MotivoInvalido(string motivo)
        {
            var fluxo = Fluxo();

            fluxo.Cancelar(DestinoDoCodigo.Absorver, motivo, "s", "n", T0.AddMinutes(5)).Errors[0].Code.Should().Be("cancelamento.motivo-invalido");
            fluxo.Cancelado.Should().BeFalse();
        }

        [Fact, DisplayName("Motivo com mais de 2000 caracteres é recusado")]
        public void MotivoLongo()
        {
            Fluxo().Cancelar(DestinoDoCodigo.Absorver, new string('x', 2001), "s", "n", T0).Errors[0].Code.Should().Be("cancelamento.motivo-invalido");
        }

        [Fact, DisplayName("Fluxo cancelado fora do Superado: não é elegível para ser Superado no qa")]
        public void CanceladoNaoESuperavel()
        {
            var velho = Fluxo(1);
            var novo = Fluxo(2);
            velho.ElegivelParaSuperarNoQa(novo).Should().BeTrue();

            velho.Cancelar(DestinoDoCodigo.Absorver, Motivo, "s", "n", T0);

            velho.ElegivelParaSuperarNoQa(novo).Should().BeFalse();
        }

        [Theory, DisplayName("Fluxo cancelado libera a ocupação do hml e da produção")]
        [InlineData(AmbienteDeploy.Hml)]
        [InlineData(AmbienteDeploy.Producao)]
        public void CanceladoLiberaOcupacao(AmbienteDeploy ambiente)
        {
            var fluxo = Fluxo();
            fluxo.DeveLiberarOcupacao(ambiente, reservouProducao: false).Should().BeFalse();

            fluxo.Cancelar(DestinoDoCodigo.Absorver, Motivo, "s", "n", T0);

            fluxo.DeveLiberarOcupacao(ambiente, reservouProducao: false).Should().BeTrue();
        }

        [Fact, DisplayName("Desvincular guarda a Entrega de origem e passa o Fluxo para a Entrega própria")]
        public void Desvincular()
        {
            var fluxo = Fluxo();
            var origem = fluxo.EntregaId;

            fluxo.PassarParaEntrega(77);

            (fluxo.EntregaId, fluxo.DesvinculadaDeEntregaId).Should().Be((77L, (long?)origem));
        }

        [Fact, DisplayName("Entrega: Cancelar com todos os Fluxos vivos cancelados grava a situação cancelada; Entrega encerrada não cancela")]
        public void EntregaCancelada()
        {
            var projeto = ProjetoEntity.Criar(0, 101, "g/p", "p", Stack.Dotnet);
            var entrega = EntregaEntity.Abrir(App, Quem, [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)])], T0).Value;
            entrega.Fluxos[0].Cancelar(DestinoDoCodigo.Absorver, Motivo, "s", "n", T0);

            entrega.EncerrarSeCancelada().Should().BeTrue();

            entrega.Situacao.Should().Be(SituacaoEntrega.Cancelada);
            entrega.EncerrarSeCancelada().Should().BeFalse();
        }

        [Fact, DisplayName("Entrega: com Fluxo vivo restante não encerra como cancelada")]
        public void EntregaComVivoNaoCancela()
        {
            var itens = new[] { 1, 2 }.Select(i =>
                new FluxoDaEntrega(ProjetoEntity.Criar(0, 100 + i, $"g/p{i}", $"p{i}", Stack.Dotnet), true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)])).ToList();
            var entrega = EntregaEntity.Abrir(App, Quem, itens, T0).Value;
            entrega.Fluxos[0].Cancelar(DestinoDoCodigo.Absorver, Motivo, "s", "n", T0);

            entrega.EncerrarSeCancelada().Should().BeFalse();
            entrega.Situacao.Should().Be(SituacaoEntrega.Aberta);
        }
    }
}
