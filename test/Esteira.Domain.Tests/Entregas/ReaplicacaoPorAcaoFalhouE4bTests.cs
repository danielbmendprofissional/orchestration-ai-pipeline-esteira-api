using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;

namespace Esteira.Domain.Tests.Entregas
{
    // E4b.7 (achado da E4b.1): EstadoDoRotulo trata a Ação `falhou` sem RotuloFalhouEm como `falhou`; Reaplicar tem de aceitar o mesmo estado.
    [Trait("Fatia", "E4b")]
    public class ReaplicacaoPorAcaoFalhouE4bTests
    {
        private static readonly DateTime T0 = new(2026, 12, 11, 10, 0, 0, DateTimeKind.Utc);
        private static readonly AplicacaoEntity App = AplicacaoEntity.Criar("App", "APP", 1, "g").Value;
        private static readonly PessoaEntity Quem = PessoaEntity.Criar("sub", "Fulano", "f@x.com", T0);

        private static FluxoEntity FluxoComNumero()
        {
            var projeto = ProjetoEntity.Criar(0, 101, "g/p", "p", Stack.Dotnet);
            projeto.Id = 10;
            var f = EntregaEntity.Abrir(App, Quem, [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)])], T0).Value.Fluxos[0];
            f.Id = 1;
            f.AtribuirVersao(VersaoPublicada.Criar("1.0.0").Value).IsSuccess.Should().BeTrue();
            return f;
        }

        [Fact, DisplayName("Reaplicar aceita a Ação falhou mesmo sem RotuloFalhouEm (esgotou sem webhook): tentativa sobe e a falha segue nula")]
        public void ReaplicaComAcaoFalhou()
        {
            var f = FluxoComNumero();

            var r = f.PrepararReaplicacaoDoRotulo(acaoFalhou: true);

            r.IsSuccess.Should().BeTrue();
            (f.TentativasDeRotulo, f.RotuloFalhouEm).Should().Be((1, (DateTime?)null));
        }

        [Fact, DisplayName("Ação rotular Cancelada conta como rótulo falhou (senão ficaria pendente sem saída)")]
        public void CanceladaEFalhou()
        {
            var f = FluxoComNumero();
            var acao = AcaoBotEntity.CriarDeFluxo(0, 10, 1, TipoAcaoBot.Rotular, AmbienteDeploy.Producao, 0, 3, T0).Value;
            acao.Cancelar(T0.AddMinutes(1)).IsSuccess.Should().BeTrue();

            EstadoDoRotulo.Calcular(f, acao, flagLigada: true).Should().Be(EstadoRotulo.Falhou);
        }

        [Fact, DisplayName("Reaplicar com a Ação falhou continua recusada se o Fluxo já foi rotulado ou não tem número")]
        public void AcaoFalhouNaoBurlaAsOutrasRegras()
        {
            var rotulado = FluxoComNumero();
            rotulado.RegistrarRotuloAplicado(T0);
            rotulado.PrepararReaplicacaoDoRotulo(acaoFalhou: true).IsSuccess.Should().BeFalse();

            var projeto = ProjetoEntity.Criar(0, 101, "g/p", "p", Stack.Dotnet);
            var semNumero = EntregaEntity.Abrir(App, Quem, [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)])], T0).Value.Fluxos[0];
            semNumero.PrepararReaplicacaoDoRotulo(acaoFalhou: true).IsSuccess.Should().BeFalse();
        }
    }
}
