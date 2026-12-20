using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas.Liberacao;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Entregas;

namespace Esteira.Application.Tests.Entregas.Liberacao
{
    // E6.5: Fluxo cancelado não oferece Liberar, Desligar nem Reaplicar (como o Superado).
    [Trait("Fatia", "E6")]
    public class RegrasDaLiberacaoFluxoCanceladoE6Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc);

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        [Fact, DisplayName("E6.5: Fluxo cancelado: PodeLiberar, PodeDesligar e PodeReaplicar são falsos")]
        public void CanceladoNaoOferece()
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, 7);
            var pessoa = Id(PessoaEntity.Criar("sub-1", "Fulano", "f@x.com", T0), 3);
            var api = Id(ProjetoEntity.Criar(7, 101, "g/api", "api", Stack.Dotnet), 10);
            var entrega = Id(EntregaEntity.Abrir(aplicacao, pessoa, [new FluxoDaEntrega(api, true, TipoMudanca.Minor, [new FatiaDaEntrega("B3", true)])], T0).Value, 20);
            var fluxo = Id(entrega.Fluxos[0], 30);
            var l = LiberacaoDaFatiaEntity.Criar(7, 20, "B3", semFlag: false, T0);
            var flag = FlagDoAmbienteEntity.Criar(10, "B3", true, "sub-0", T0);
            flag.MarcarAplicado(T0);
            fluxo.Cancelar(DestinoDoCodigo.Absorver, "motivo com mais de dez caracteres", "sub-x", "Fulano", T0.AddMinutes(1)).IsSuccess.Should().BeTrue();
            var mor = new AcessoAplicacao(true, []);

            RegrasDaLiberacao.PodeLiberar(fluxo, new EstadoDaEntrega(EstadoEntrega.PublicadaAguardandoLiberacao, null), mor, false).Should().BeFalse();
            RegrasDaLiberacao.PodeDesligar(fluxo, mor, [l], [flag]).Should().BeFalse();
            RegrasDaLiberacao.PodeReaplicar(fluxo, mor, [l], [flag]).Should().BeFalse();
        }
    }
}
