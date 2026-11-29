using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;

namespace Esteira.Domain.Tests.Entregas
{
    // E2b (spec 04-excecoes.md, critério 8): EtapaFluxoEntity.Desbloquear.
    [Trait("Fatia", "E2b")]
    public class EtapaFluxoDesbloquearTests
    {
        private static readonly DateTime T0 = new(2026, 11, 28, 10, 0, 0, DateTimeKind.Utc);
        private static readonly DateTime T1 = T0.AddMinutes(5);
        private static readonly DateTime T2 = T0.AddMinutes(10);
        private static readonly DateTime T3 = T0.AddMinutes(15);
        private static readonly AplicacaoEntity App = AplicacaoEntity.Criar("App", "APP", 1, "g").Value;
        private static readonly PessoaEntity Pessoa = PessoaEntity.Criar("sub", "Fulano", "f@x.com", T0);

        private static EtapaFluxoEntity Qa()
        {
            var itens = new[] { new FluxoDaEntrega(ProjetoEntity.Criar(0, 101, "g/p1", "p1", Stack.Dotnet), true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)]) };
            return EntregaEntity.Abrir(App, Pessoa, itens, T0).Value.Fluxos[0].Etapa(EtapaDoFluxo.Qa);
        }

        private static EtapaFluxoEntity Bloqueada(string codigo)
        {
            var etapa = Qa();
            etapa.IniciarExecucao(7, T1);
            etapa.Bloquear(codigo, T2).IsSuccess.Should().BeTrue();
            return etapa;
        }

        [Fact, DisplayName("Desbloquear: bloqueada por resultado.bloqueado -> aguardando-aprovacao, limpa CodigoFalha, atualiza o relógio")]
        public void DesbloqueiaResultado()
        {
            var etapa = Bloqueada("resultado.bloqueado");

            var r = etapa.Desbloquear(T3);

            r.IsSuccess.Should().BeTrue();
            (etapa.Estado, etapa.CodigoFalha, etapa.UltimoEventoEm, etapa.AtualizadaEm).Should().Be((EstadoEtapa.AguardandoAprovacao, (string?)null, T3, T3));
        }

        [Fact, DisplayName("Desbloquear: bloqueada por gate.bloqueado continua bloqueada (só a reexecução tira)")]
        public void GateContinuaBloqueada()
        {
            var etapa = Bloqueada("gate.bloqueado");

            var r = etapa.Desbloquear(T3);

            r.IsSuccess.Should().BeFalse();
            r.Errors[0].Code.Should().Be("etapa.transicao-invalida");
            (etapa.Estado, etapa.CodigoFalha, etapa.UltimoEventoEm).Should().Be((EstadoEtapa.Bloqueada, "gate.bloqueado", T2));
        }

        [Fact, DisplayName("Desbloquear: qualquer outro estado é recusado e não muda nada")]
        public void OutrosEstados()
        {
            var etapa = Qa();
            etapa.Desbloquear(T3).IsSuccess.Should().BeFalse();
            etapa.Estado.Should().Be(EstadoEtapa.NaoIniciado);

            etapa.IniciarExecucao(7, T1);
            etapa.Desbloquear(T3).IsSuccess.Should().BeFalse();
            etapa.Estado.Should().Be(EstadoEtapa.Executando);
        }
    }
}
