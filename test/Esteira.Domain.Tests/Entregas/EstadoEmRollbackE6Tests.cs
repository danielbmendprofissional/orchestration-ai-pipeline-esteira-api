using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;

namespace Esteira.Domain.Tests.Entregas
{
    // E6.1 (critério 16): em-rollback calculado no Fluxo e na Entrega (o primeiro da ordem da ADR-0023); Fluxo cancelado fora dos cálculos.
    [Trait("Fatia", "E6")]
    public class EstadoEmRollbackE6Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 18, 10, 0, 0, DateTimeKind.Utc);
        private static readonly AplicacaoEntity App = AplicacaoEntity.Criar("App", "APP", 1, "g").Value;
        private static readonly PessoaEntity Quem = PessoaEntity.Criar("sub", "Fulano", "f@x.com", T0);

        private static EntregaEntity Entrega()
        {
            var itens = new[] { 1, 2 }.Select(i =>
                new FluxoDaEntrega(ProjetoEntity.Criar(0, 100 + i, $"g/p{i}", $"p{i}", Stack.Dotnet), true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)])).ToList();
            var e = EntregaEntity.Abrir(App, Quem, itens, T0).Value;
            for (var i = 0; i < e.Fluxos.Count; i++) e.Fluxos[i].Id = i + 1;
            return e;
        }

        private static void Publicar(FluxoEntity f)
        {
            var prd = f.Etapa(EtapaDoFluxo.Prd);
            prd.IniciarExecucao(1, T0.AddMinutes(1));
            prd.AplicarStatusDaPipeline("success", T0.AddMinutes(2));
        }

        [Fact, DisplayName("16: Fluxo revertido com o Projeto em rollback é em-rollback")]
        public void FluxoEmRollback()
        {
            var f = Entrega().Fluxos[0];
            Publicar(f);
            f.RegistrarReversao(5, T0);

            EstadoDoFluxo.Calcular(f, emFila: false, projetoEmRollback: true).Estado.Should().Be(EstadoFluxo.EmRollback);
        }

        [Fact, DisplayName("16: revertido com o Projeto já fora do rollback volta ao estado das Etapas")]
        public void ForaDoRollback()
        {
            var f = Entrega().Fluxos[0];
            Publicar(f);
            f.RegistrarReversao(5, T0);

            EstadoDoFluxo.Calcular(f, emFila: false, projetoEmRollback: false).Estado.Should().Be(EstadoFluxo.EmAndamento);
        }

        [Fact, DisplayName("16: Fluxo não revertido ignora projetoEmRollback")]
        public void NaoRevertido()
        {
            var f = Entrega().Fluxos[0];

            EstadoDoFluxo.Calcular(f, emFila: false, projetoEmRollback: true).Estado.Should().NotBe(EstadoFluxo.EmRollback);
        }

        [Fact, DisplayName("16: Entrega com Fluxo em rollback é em-rollback, antes de bloqueada-ou-falha")]
        public void EntregaEmRollbackAntesDeFalha()
        {
            var e = Entrega();
            Publicar(e.Fluxos[0]);
            e.Fluxos[0].RegistrarReversao(5, T0);
            var prd = e.Fluxos[1].Etapa(EtapaDoFluxo.Prd);
            prd.IniciarExecucao(2, T0);
            prd.AplicarStatusDaPipeline("failed", T0.AddMinutes(3));
            EstadoDaEntrega.Calcular(e.Fluxos).Estado.Should().Be(EstadoEntrega.BloqueadaOuFalha);

            var estado = EstadoDaEntrega.Calcular(e.Fluxos, fluxosEmRollback: [e.Fluxos[0].Id]);

            estado.Estado.Should().Be(EstadoEntrega.EmRollback);
        }

        [Fact, DisplayName("16: em-rollback vem antes até da Liberação decidida (EstadoComLiberacao)")]
        public void EmRollbackAntesDaLiberacao()
        {
            var e = Entrega();
            e.Fluxos.ToList().ForEach(Publicar);
            e.Fluxos[0].RegistrarReversao(5, T0);

            e.EstadoComLiberacao([], fluxosEmRollback: [e.Fluxos[0].Id]).Estado.Should().Be(EstadoEntrega.EmRollback);
        }

        [Fact, DisplayName("16: sem Fluxo em rollback na lista, o estado não muda")]
        public void ListaVazia()
        {
            var e = Entrega();

            EstadoDaEntrega.Calcular(e.Fluxos, fluxosEmRollback: []).Should().Be(EstadoDaEntrega.Calcular(e.Fluxos));
        }

        [Fact, DisplayName("16: Fluxo cancelado fora do cálculo da Entrega (a falha dele não bloqueia)")]
        public void CanceladoForaDoCalculo()
        {
            var e = Entrega();
            var prd = e.Fluxos[1].Etapa(EtapaDoFluxo.Prd);
            prd.IniciarExecucao(2, T0);
            prd.AplicarStatusDaPipeline("failed", T0.AddMinutes(3));
            EstadoDaEntrega.Calcular(e.Fluxos).Estado.Should().Be(EstadoEntrega.BloqueadaOuFalha);

            e.Fluxos[1].Cancelar(DestinoDoCodigo.Absorver, "motivo qualquer", "s", "n", T0);

            EstadoDaEntrega.Calcular(e.Fluxos).Estado.Should().Be(EstadoEntrega.EmAndamento);
        }
    }
}
