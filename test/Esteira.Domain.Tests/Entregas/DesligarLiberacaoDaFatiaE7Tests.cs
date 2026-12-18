using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;

namespace Esteira.Domain.Tests.Entregas
{
    // E7.4 (critérios 14 e 20, parte de domínio): Desligar devolve a Fatia a aguardando; a decisão guarda a autoaprovação.
    [Trait("Fatia", "E7")]
    public class DesligarLiberacaoDaFatiaE7Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc);

        private static LiberacaoDaFatiaEntity Em(EstadoLiberacao estado)
        {
            var l = LiberacaoDaFatiaEntity.Criar(7, 30, "B2", semFlag: false, T0);
            if (estado == EstadoLiberacao.Aguardando)
                return l;
            l.Decidir("sub-1", "Ana", T0).IsSuccess.Should().BeTrue();
            if (estado == EstadoLiberacao.Liberada)
                l.MarcarLiberada(T0).IsSuccess.Should().BeTrue();
            if (estado == EstadoLiberacao.FalhaAoLiberar)
                l.MarcarFalhaAoLiberar().IsSuccess.Should().BeTrue();
            return l;
        }

        [Theory, DisplayName("14: Fatia liberada ou com falha ao liberar volta a aguardando ao desligar")]
        [InlineData(EstadoLiberacao.Liberada)]
        [InlineData(EstadoLiberacao.FalhaAoLiberar)]
        public void DesligaVoltaAAguardando(EstadoLiberacao estado)
        {
            var l = Em(estado);

            l.Desligar().IsSuccess.Should().BeTrue();

            l.Estado.Should().Be(EstadoLiberacao.Aguardando);
        }

        [Fact, DisplayName("14: Fatia aguardando não está ligada: 409 flag.nao-esta-ligada")]
        public void AguardandoNaoEstaLigada()
        {
            var r = Em(EstadoLiberacao.Aguardando).Desligar();

            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("flag.nao-esta-ligada", TipoErro.Conflict));
        }

        [Fact, DisplayName("14: Fatia liberando está em aplicação: 409 flag.em-aplicacao")]
        public void LiberandoEstaEmAplicacao()
        {
            var r = Em(EstadoLiberacao.Liberando).Desligar();

            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("flag.em-aplicacao", TipoErro.Conflict));
        }

        [Fact, DisplayName("20: a decisão guarda a autoaprovação e o motivo")]
        public void DecisaoGuardaAutoaprovacao()
        {
            var l = LiberacaoDaFatiaEntity.Criar(7, 30, "B2", semFlag: false, T0);

            l.Decidir("sub-1", "Ana", T0, autoaprovacao: true, motivoAutoaprovacao: "Abri o Fluxo e sou o único responsável hoje").IsSuccess.Should().BeTrue();

            (l.Autoaprovacao, l.MotivoAutoaprovacao).Should().Be((true, "Abri o Fluxo e sou o único responsável hoje"));
        }

        [Fact, DisplayName("20: sem autoaprovação a decisão grava Autoaprovacao=false e sem motivo")]
        public void DecisaoSemAutoaprovacao()
        {
            var l = Em(EstadoLiberacao.Liberando);

            (l.Autoaprovacao, l.MotivoAutoaprovacao).Should().Be((false, null));
        }
    }
}
