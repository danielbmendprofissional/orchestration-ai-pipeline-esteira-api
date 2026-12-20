using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Application.Entregas.Orquestracao;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;

namespace Esteira.Application.Tests.Entregas
{
    // E6 (critério 18): Fluxo cancelado (ou Superado) não reaplica rótulo; o REVERTIDO pode (a versão segue "publicada e nunca reaproveitada"). Rota e `podeReaplicarRotulo` usam o mesmo predicado.
    [Trait("Fatia", "E6")]
    public class ReaplicarRotuloFluxoInoperavelE6Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 18, 10, 0, 0, DateTimeKind.Utc);

        private static void Definir(Esteira.Domain.Common.Base.EntityBase e, long id)
            => typeof(Esteira.Domain.Common.Base.EntityBase).GetProperty("Id")!.SetValue(e, id);

        private static FluxoEntity ComRotuloFalho()
        {
            var app = AplicacaoEntity.Criar("App", "APP", 1, "g").Value;
            var quem = PessoaEntity.Criar("sub", "Fulano", "f@x.com", T0);
            var projeto = ProjetoEntity.Criar(0, 101, "g/p", "p", Stack.Dotnet);
            Definir(projeto, 10);
            var f = EntregaEntity.Abrir(app, quem, [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)])], T0).Value.Fluxos[0];
            Definir(f, 1);
            f.AtribuirVersao(VersaoPublicada.Criar("1.0.0").Value).IsSuccess.Should().BeTrue();
            var prd = f.Etapa(EtapaDoFluxo.Prd);
            prd.IniciarExecucao(1, T0.AddMinutes(1));
            prd.AplicarStatusDaPipeline("success", T0.AddMinutes(2));
            f.RegistrarRotuloFalhou(T0.AddMinutes(3));
            return f;
        }

        [Fact, DisplayName("18: referência: Fluxo operável com rótulo falho aceita reaplicar")]
        public void OperavelReaplica()
            => RegrasDaVersao.ReaplicacaoValida(ComRotuloFalho(), null, T0.AddMinutes(4), TimeSpan.FromMinutes(5)).Should().BeTrue();

        [Fact, DisplayName("18: Fluxo revertido ainda pode reaplicar rótulo (a versão continua publicada)")]
        public void RevertidoReaplica()
        {
            var f = ComRotuloFalho();
            f.RegistrarReversao(5, T0.AddMinutes(4)).IsSuccess.Should().BeTrue();

            RegrasDaVersao.ReaplicacaoValida(f, null, T0.AddMinutes(5), TimeSpan.FromMinutes(5)).Should().BeTrue();
        }

        [Fact, DisplayName("18: Fluxo cancelado não reaplica rótulo")]
        public void CanceladoNaoReaplica()
        {
            var f = ComRotuloFalho();
            typeof(FluxoEntity).GetProperty(nameof(FluxoEntity.CanceladoEm))!.SetValue(f, T0.AddMinutes(4));

            RegrasDaVersao.ReaplicacaoValida(f, null, T0.AddMinutes(5), TimeSpan.FromMinutes(5)).Should().BeFalse();
        }
    }
}
