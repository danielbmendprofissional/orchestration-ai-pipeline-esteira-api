using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;

namespace Esteira.Domain.Tests.Entregas
{
    // E4.1 (Dados): Etapa.TentativasDeDisparo sobe a cada Reexecutar e só vale com a Etapa falhou ou barrada no gate.
    [Trait("Fatia", "E4")]
    public class EtapaFluxoReexecucaoE4Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);

        private static EtapaFluxoEntity Qa()
        {
            var app = AplicacaoEntity.Criar("App", "APP", 1, "g").Value;
            var pessoa = PessoaEntity.Criar("s", "N", "n@x.com", T0);
            var itens = new[] { new FluxoDaEntrega(ProjetoEntity.Criar(0, 101, "g/p", "p", Stack.Dotnet), true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", false)]) };
            return EntregaEntity.Abrir(app, pessoa, itens, T0).Value.Fluxos[0].Etapa(EtapaDoFluxo.Qa);
        }

        [Fact, DisplayName("TentativasDeDisparo começa em 0")]
        public void ComecaEmZero() => Qa().TentativasDeDisparo.Should().Be(0);

        [Fact, DisplayName("Reexecutar uma Etapa falhou sobe TentativasDeDisparo")]
        public void Sobe()
        {
            var qa = Qa();
            qa.IniciarExecucao(1, T0.AddMinutes(1));
            qa.AplicarStatusDaPipeline("failed", T0.AddMinutes(2));

            qa.Reexecutar(T0.AddMinutes(3)).IsSuccess.Should().BeTrue();
            qa.Reexecutar(T0.AddMinutes(4)).IsSuccess.Should().BeTrue();

            qa.TentativasDeDisparo.Should().Be(2);
        }

        [Theory]
        [InlineData("gate.bloqueado", true)]
        [InlineData("gate.analise-com-erro", true)]
        [InlineData("resultado.bloqueado", false)]
        public void Bloqueada_so_reexecuta_quando_o_gate_barrou_antes_do_deploy(string motivo, bool aceita)
        {
            var qa = Qa();
            qa.IniciarExecucao(1, T0.AddMinutes(1));
            qa.Bloquear(motivo, T0.AddMinutes(2));

            qa.Reexecutar(T0.AddMinutes(3)).IsSuccess.Should().Be(aceita);

            qa.TentativasDeDisparo.Should().Be(aceita ? 1 : 0);
        }

        [Fact, DisplayName("Reexecutar fora de falhou é recusado com etapa.reexecucao-invalida e não sobe a contagem")]
        public void ForaDeFalhou()
        {
            var qa = Qa();

            var r = qa.Reexecutar(T0.AddMinutes(3));

            r.IsSuccess.Should().BeFalse();
            r.Errors.Single().Code.Should().Be("etapa.reexecucao-invalida");
            qa.TentativasDeDisparo.Should().Be(0);
        }
    }
}
