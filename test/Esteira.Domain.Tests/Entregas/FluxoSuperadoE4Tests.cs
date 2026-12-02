using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;

namespace Esteira.Domain.Tests.Entregas
{
    // E4.1 (critérios 10 e 12): Superado, estado do Fluxo, liberação da ocupação e Entrega Superada.
    [Trait("Fatia", "E4")]
    public class FluxoSuperadoE4Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        private static readonly AplicacaoEntity App = AplicacaoEntity.Criar("App", "APP", 1, "g").Value;
        private static readonly PessoaEntity Quem = PessoaEntity.Criar("sub", "Fulano", "f@x.com", T0);

        private static EntregaEntity Entrega(int projetos = 1)
        {
            var itens = Enumerable.Range(0, projetos)
                .Select(i => new FluxoDaEntrega(ProjetoEntity.Criar(0, 101 + i, $"g/p{i}", $"p{i}", Stack.Dotnet), true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)]))
                .ToList();
            var entrega = EntregaEntity.Abrir(App, Quem, itens, T0).Value;
            for (var i = 0; i < entrega.Fluxos.Count; i++) entrega.Fluxos[i].Id = i + 1;
            return entrega;
        }

        private static FluxoEntity Fluxo(long id = 1, long projetoId = 10)
        {
            var projeto = ProjetoEntity.Criar(0, 101, "g/p", "p", Stack.Dotnet);
            projeto.Id = projetoId;
            var itens = new[] { new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)]) };
            var f = EntregaEntity.Abrir(App, Quem, itens, T0).Value.Fluxos[0];
            f.Id = id;
            return f;
        }

        [Fact, DisplayName("Critério 12: Superar grava SuperadoEm e o Fluxo que superou; o estado calculado é superado")]
        public void SuperarGrava()
        {
            var fluxo = Fluxo();

            fluxo.Superar(9, T0.AddMinutes(1)).IsSuccess.Should().BeTrue();

            (fluxo.Superado, fluxo.SuperadoEm, fluxo.SuperadoPorFluxoId).Should().Be((true, T0.AddMinutes(1), 9L));
            EstadoDoFluxo.Calcular(fluxo, emFila: false).Estado.Should().Be(EstadoFluxo.Superado);
        }

        [Fact, DisplayName("Critério 12: Superado nunca volta: superar de novo é idempotente e não muda os dados")]
        public void SuperarIdempotente()
        {
            var fluxo = Fluxo();
            fluxo.Superar(9, T0.AddMinutes(1));

            fluxo.Superar(10, T0.AddMinutes(5)).IsSuccess.Should().BeTrue();

            (fluxo.SuperadoEm, fluxo.SuperadoPorFluxoId).Should().Be((T0.AddMinutes(1), 9L));
        }

        [Fact, DisplayName("Critério 12: o Fluxo não supera a si mesmo")]
        public void NaoSuperaASiMesmo()
        {
            var fluxo = Fluxo(4);

            fluxo.Superar(4, T0).IsSuccess.Should().BeFalse();
            fluxo.Superado.Should().BeFalse();
        }

        [Fact, DisplayName("Critério 19: Superar escreve cada Etapa do Fluxo (token de concorrência), para a decisão concorrente da mesma Etapa perder; idempotente não escreve de novo")]
        public void SuperarTocaAsEtapas()
        {
            var fluxo = Fluxo();
            var antes = fluxo.Etapas.ToDictionary(e => e.Etapa, e => e.AtualizadaEm);

            fluxo.Superar(9, T0.AddMinutes(1)).IsSuccess.Should().BeTrue();

            fluxo.Etapas.Should().OnlyContain(e => e.AtualizadaEm > antes[e.Etapa]);
            var depois = fluxo.Etapas.ToDictionary(e => e.Etapa, e => e.AtualizadaEm);
            fluxo.Superar(10, T0.AddMinutes(5)).IsSuccess.Should().BeTrue();
            fluxo.Etapas.Should().OnlyContain(e => e.AtualizadaEm == depois[e.Etapa]);
        }

        [Theory, DisplayName("Critério 12: elegível ao Superado no qa quando a Etapa qa ainda não foi aprovada")]
        [InlineData(EstadoEtapa.NaoIniciado, true)]
        [InlineData(EstadoEtapa.Executando, true)]
        [InlineData(EstadoEtapa.AguardandoAprovacao, true)]
        [InlineData(EstadoEtapa.Bloqueada, true)]
        [InlineData(EstadoEtapa.Falhou, true)]
        [InlineData(EstadoEtapa.Concluido, false)]
        [InlineData(EstadoEtapa.Pulada, false)]
        public void ElegivelNoQa(EstadoEtapa estadoQa, bool esperado)
        {
            var velho = Fluxo(1);
            var novo = Fluxo(2);
            Levar(velho.Etapa(EtapaDoFluxo.Qa), estadoQa);

            velho.ElegivelParaSuperarNoQa(novo).Should().Be(esperado);
        }

        [Fact, DisplayName("Critério 12: só Fluxo mais velho, do mesmo Projeto e ainda vivo é elegível")]
        public void ElegibilidadeRestringe()
        {
            var velho = Fluxo(5);

            velho.ElegivelParaSuperarNoQa(Fluxo(6, projetoId: 11)).Should().BeFalse("outro Projeto");
            velho.ElegivelParaSuperarNoQa(Fluxo(5)).Should().BeFalse("não é mais velho que si mesmo");
            velho.ElegivelParaSuperarNoQa(Fluxo(4)).Should().BeFalse("é mais novo");
            velho.Superar(99, T0);
            velho.ElegivelParaSuperarNoQa(Fluxo(6)).Should().BeFalse("já Superado");
        }

        [Fact, DisplayName("Critério 8: Fluxo na fila tem estado em-fila; Superado vence a fila")]
        public void EmFila()
        {
            var fluxo = Fluxo();

            EstadoDoFluxo.Calcular(fluxo, emFila: true).Estado.Should().Be(EstadoFluxo.EmFila);

            fluxo.Superar(9, T0);
            EstadoDoFluxo.Calcular(fluxo, emFila: true).Estado.Should().Be(EstadoFluxo.Superado);
        }

        [Fact, DisplayName("Critério 8: sem fila nem Superado, o estado vem das Etapas como antes")]
        public void EstadoDasEtapas()
        {
            var fluxo = Fluxo();
            fluxo.Etapa(EtapaDoFluxo.Qa).IniciarExecucao(1, T0.AddMinutes(1));
            EstadoDoFluxo.Calcular(fluxo, emFila: false).Estado.Should().Be(EstadoFluxo.EmAndamento);

            fluxo.Etapa(EtapaDoFluxo.Qa).AplicarStatusDaPipeline("success", T0.AddMinutes(2));
            var e = EstadoDoFluxo.Calcular(fluxo, emFila: false);
            (e.Estado, e.VezDe).Should().Be((EstadoFluxo.AguardandoAprovacao, VezDe.AprovadorTecnico));

            fluxo.Etapa(EtapaDoFluxo.Qa).AplicarStatusDaPipeline("failed", T0.AddMinutes(3));
            fluxo.Etapa(EtapaDoFluxo.Qa).IniciarExecucao(1, T0.AddMinutes(4));
            fluxo.Etapa(EtapaDoFluxo.Qa).AplicarStatusDaPipeline("failed", T0.AddMinutes(5));
            EstadoDoFluxo.Calcular(fluxo, emFila: false).Estado.Should().Be(EstadoFluxo.BloqueadaOuFalha);
        }

        [Theory, DisplayName("Critério 10: hml libera quando a Etapa hml fica reprovada/pulada; falhou e bloqueada mantêm")]
        [InlineData(EstadoEtapa.Reprovada, true)]
        [InlineData(EstadoEtapa.Pulada, true)]
        [InlineData(EstadoEtapa.Falhou, false)]
        [InlineData(EstadoEtapa.Bloqueada, false)]
        [InlineData(EstadoEtapa.Executando, false)]
        [InlineData(EstadoEtapa.AguardandoAprovacao, false)]
        [InlineData(EstadoEtapa.Concluido, false)]
        public void LiberacaoDoHml(EstadoEtapa estadoHml, bool libera)
        {
            var fluxo = Fluxo();
            Levar(fluxo.Etapa(EtapaDoFluxo.Hml), estadoHml);

            fluxo.DeveLiberarOcupacao(AmbienteDeploy.Hml, reservouProducao: false).Should().Be(libera);
        }

        [Fact, DisplayName("Critério 10: hml também libera ao reservar a produção, e ao ser Superado")]
        public void HmlLiberaAoReservarProducaoOuSuperar()
        {
            var fluxo = Fluxo();
            Levar(fluxo.Etapa(EtapaDoFluxo.Hml), EstadoEtapa.Concluido);
            fluxo.DeveLiberarOcupacao(AmbienteDeploy.Hml, reservouProducao: false).Should().BeFalse();
            fluxo.DeveLiberarOcupacao(AmbienteDeploy.Hml, reservouProducao: true).Should().BeTrue();

            var outro = Fluxo();
            Levar(outro.Etapa(EtapaDoFluxo.Hml), EstadoEtapa.Falhou);
            outro.Superar(9, T0);
            outro.DeveLiberarOcupacao(AmbienteDeploy.Hml, false).Should().BeTrue();
            outro.DeveLiberarOcupacao(AmbienteDeploy.Producao, false).Should().BeTrue();
        }

        [Theory, DisplayName("Critério 10: produção libera quando o prd fica concluido; falhou e bloqueada mantêm")]
        [InlineData(EstadoEtapa.Concluido, true)]
        [InlineData(EstadoEtapa.Falhou, false)]
        [InlineData(EstadoEtapa.Bloqueada, false)]
        [InlineData(EstadoEtapa.Executando, false)]
        [InlineData(EstadoEtapa.NaoIniciado, false)]
        public void LiberacaoDaProducao(EstadoEtapa estadoPrd, bool libera)
        {
            var fluxo = Fluxo();
            Levar(fluxo.Etapa(EtapaDoFluxo.Prd), estadoPrd);

            fluxo.DeveLiberarOcupacao(AmbienteDeploy.Producao, false).Should().Be(libera);
        }

        [Fact, DisplayName("Critério 10: qa não tem ocupação, nunca libera")]
        public void QaNaoLibera()
            => Fluxo().DeveLiberarOcupacao(AmbienteDeploy.Qa, false).Should().BeFalse();

        [Fact, DisplayName("Critério 12: todos os Fluxos Superados -> Entrega Superada, encerrada")]
        public void EntregaSuperada()
        {
            var entrega = Entrega(2);
            entrega.Fluxos[0].Superar(90, T0);
            entrega.Fluxos[1].Superar(91, T0);

            entrega.Estado.Estado.Should().Be(EstadoEntrega.Superada);
            entrega.EncerrarSeSuperada().Should().BeTrue();
            entrega.Situacao.Should().Be(SituacaoEntrega.Encerrada);
        }

        [Fact, DisplayName("Critério 12: enquanto sobra um Fluxo vivo a Entrega continua aberta")]
        public void EntregaContinuaComFluxoVivo()
        {
            var entrega = Entrega(2);
            entrega.Fluxos[0].Superar(90, T0);

            entrega.Estado.Estado.Should().NotBe(EstadoEntrega.Superada);
            entrega.EncerrarSeSuperada().Should().BeFalse();
            entrega.Situacao.Should().Be(SituacaoEntrega.Aberta);
        }

        [Fact, DisplayName("Critério 12: o estado da Entrega ignora as Etapas de Fluxo Superado")]
        public void EstadoIgnoraSuperado()
        {
            var entrega = Entrega(2);
            Levar(entrega.Fluxos[0].Etapa(EtapaDoFluxo.Qa), EstadoEtapa.Falhou);
            entrega.Estado.Estado.Should().Be(EstadoEntrega.BloqueadaOuFalha);

            entrega.Fluxos[0].Superar(90, T0);

            entrega.Estado.Estado.Should().Be(EstadoEntrega.EmAndamento);
        }

        // Leva a Etapa ao estado pelos métodos públicos do domínio.
        private static void Levar(EtapaFluxoEntity e, EstadoEtapa alvo)
        {
            var t = T0.AddMinutes(1);
            switch (alvo)
            {
                case EstadoEtapa.NaoIniciado: break;
                case EstadoEtapa.Executando: e.IniciarExecucao(1, t); break;
                case EstadoEtapa.AguardandoAprovacao: e.IniciarExecucao(1, t); e.AplicarStatusDaPipeline("success", t.AddMinutes(1)); break;
                case EstadoEtapa.Concluido:
                    if (e.Etapa == EtapaDoFluxo.Prd) { e.IniciarExecucao(1, t); e.AplicarStatusDaPipeline("success", t.AddMinutes(1)); }
                    else { e.IniciarExecucao(1, t); e.AplicarStatusDaPipeline("success", t.AddMinutes(1)); e.Aprovar(PessoaEntity.Criar("d", "D", "d@x.com", T0), 999, false, null, t.AddMinutes(2)); }
                    break;
                case EstadoEtapa.Pulada: e.Pular("p", "m", t); break;
                case EstadoEtapa.Falhou: e.IniciarExecucao(1, t); e.AplicarStatusDaPipeline("failed", t.AddMinutes(1)); break;
                case EstadoEtapa.Bloqueada: e.IniciarExecucao(1, t); e.Bloquear("gate.bloqueado", t.AddMinutes(1)); break;
                case EstadoEtapa.Reprovada:
                    e.IniciarExecucao(1, t); e.AplicarStatusDaPipeline("success", t.AddMinutes(1));
                    e.Reprovar(PessoaEntity.Criar("d", "D", "d@x.com", T0), "motivo com dez ou mais", t.AddMinutes(2)); break;
            }
            e.Estado.Should().Be(alvo);
        }
    }
}
