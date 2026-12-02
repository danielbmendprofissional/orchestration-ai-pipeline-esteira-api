using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;

namespace Esteira.Domain.Tests.Entregas
{
    // E4.2 (critério 4): o disparo do bot falhou -> a Etapa vai a falhou com acao-bot.falhou (ocupação não é tocada aqui).
    [Trait("Fatia", "E4")]
    public class EtapaFluxoFalhaDeDisparoE4Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);

        private static EtapaFluxoEntity Qa()
        {
            var app = AplicacaoEntity.Criar("App", "APP", 1, "g").Value;
            var pessoa = PessoaEntity.Criar("s", "N", "n@x.com", T0);
            var itens = new[] { new FluxoDaEntrega(ProjetoEntity.Criar(0, 101, "g/p", "p", Stack.Dotnet), true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", false)]) };
            return EntregaEntity.Abrir(app, pessoa, itens, T0).Value.Fluxos[0].Etapa(EtapaDoFluxo.Qa);
        }

        [Fact, DisplayName("4: Etapa nao-iniciado com o disparo falho vai a falhou com CodigoFalha acao-bot.falhou")]
        public void NaoIniciado_Falha()
        {
            var qa = Qa();

            qa.FalharNoDisparo(T0.AddMinutes(1)).IsSuccess.Should().BeTrue();

            qa.Estado.Should().Be(EstadoEtapa.Falhou);
            qa.CodigoFalha.Should().Be("acao-bot.falhou");
        }

        [Fact, DisplayName("4: falha de disparo repetida (reentrega) é idempotente")]
        public void Idempotente()
        {
            var qa = Qa();
            qa.FalharNoDisparo(T0.AddMinutes(1));

            qa.FalharNoDisparo(T0.AddMinutes(2)).IsSuccess.Should().BeTrue();

            qa.Estado.Should().Be(EstadoEtapa.Falhou);
        }

        private static (FluxoEntity Fluxo, PessoaEntity Pessoa) FluxoComPrdAguardando()
        {
            var app = AplicacaoEntity.Criar("App", "APP", 1, "g").Value;
            var pessoa = PessoaEntity.Criar("s", "N", "n@x.com", T0);
            var itens = new[] { new FluxoDaEntrega(ProjetoEntity.Criar(0, 101, "g/p", "p", Stack.Dotnet), true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", false)]) };
            var fluxo = EntregaEntity.Abrir(app, pessoa, itens, T0).Value.Fluxos[0];
            fluxo.Etapa(EtapaDoFluxo.Qa).Pular("p", "motivo", T0.AddMinutes(1));
            fluxo.Etapa(EtapaDoFluxo.Hml).Pular("p", "motivo", T0.AddMinutes(1));
            fluxo.AplicarAprovacao(T0.AddMinutes(1));
            return (fluxo, pessoa);
        }

        [Fact, DisplayName("4: prd aguardando-aprovacao já confirmada pelo Publicador aceita a falha de disparo (não prende o Fluxo)")]
        public void PrdConfirmada_Falha()
        {
            var (fluxo, pessoa) = FluxoComPrdAguardando();
            var prd = fluxo.Etapa(EtapaDoFluxo.Prd);
            prd.Confirmar(pessoa, 99, false, null, T0.AddMinutes(2)).IsSuccess.Should().BeTrue();

            prd.FalharNoDisparo(T0.AddMinutes(3)).IsSuccess.Should().BeTrue();

            prd.Estado.Should().Be(EstadoEtapa.Falhou);
            prd.CodigoFalha.Should().Be("acao-bot.falhou");
        }

        [Fact, DisplayName("4: prd aguardando-aprovacao ainda não confirmada recusa a falha de disparo")]
        public void PrdNaoConfirmada_Recusa()
        {
            var (fluxo, _) = FluxoComPrdAguardando();

            fluxo.Etapa(EtapaDoFluxo.Prd).FalharNoDisparo(T0.AddMinutes(3)).IsSuccess.Should().BeFalse();
        }

        [Fact, DisplayName("4: Etapa já decidida (concluida) não volta a falhou por disparo tardio: transição inválida")]
        public void Concluida_Recusa()
        {
            var qa = Qa();
            qa.IniciarExecucao(1, T0.AddMinutes(1));
            qa.AplicarStatusDaPipeline("success", T0.AddMinutes(2));

            var r = qa.FalharNoDisparo(T0.AddMinutes(3));

            r.IsSuccess.Should().BeFalse();
            r.Errors.Single().Code.Should().Be("etapa.transicao-invalida");
            qa.Estado.Should().Be(EstadoEtapa.AguardandoAprovacao);
        }
    }
}
