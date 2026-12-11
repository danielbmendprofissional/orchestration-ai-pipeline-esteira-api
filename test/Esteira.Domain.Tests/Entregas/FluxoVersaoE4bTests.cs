using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;

namespace Esteira.Domain.Tests.Entregas
{
    // E4b.1 (critério 4): número gravado uma vez só; tipo travado; rótulo (colunas e estado calculado).
    [Trait("Fatia", "E4b")]
    public class FluxoVersaoE4bTests
    {
        private static readonly DateTime T0 = new(2026, 12, 11, 10, 0, 0, DateTimeKind.Utc);
        private static readonly AplicacaoEntity App = AplicacaoEntity.Criar("App", "APP", 1, "g").Value;
        private static readonly PessoaEntity Quem = PessoaEntity.Criar("sub", "Fulano", "f@x.com", T0);
        private static VersaoPublicada V(string t) => VersaoPublicada.Criar(t).Value;

        private static FluxoEntity Fluxo(TipoMudanca tipo = TipoMudanca.Minor)
        {
            var projeto = ProjetoEntity.Criar(0, 101, "g/p", "p", Stack.Dotnet);
            projeto.Id = 10;
            var f = EntregaEntity.Abrir(App, Quem, [new FluxoDaEntrega(projeto, true, tipo, [new FatiaDaEntrega("B2", true)])], T0).Value.Fluxos[0];
            f.Id = 1;
            return f;
        }

        private static void PrdAguardando(FluxoEntity f)
        {
            foreach (var e in new[] { EtapaDoFluxo.Qa, EtapaDoFluxo.Hml })
                f.Etapa(e).Pular("p", "m", T0);
            f.AplicarAprovacao(T0).IsSuccess.Should().BeTrue();
        }

        private static AcaoBotEntity Acao(int tentativa = 0)
            => AcaoBotEntity.CriarDeFluxo(3, 10, 1, TipoAcaoBot.Rotular, AmbienteDeploy.Producao, tentativa, 5, T0).Value;

        [Fact, DisplayName("Critério 4: AtribuirVersao grava o número uma vez; segunda chamada é recusada e não muda")]
        public void AtribuiUmaVez()
        {
            var f = Fluxo();
            f.AtribuirVersao(V("1.0.0")).IsSuccess.Should().BeTrue();
            f.Versao.Should().Be("1.0.0");

            var r = f.AtribuirVersao(V("1.1.0"));

            r.IsSuccess.Should().BeFalse();
            r.Errors[0].Code.Should().Be("fluxo.versao-ja-atribuida");
            f.Versao.Should().Be("1.0.0");
        }

        [Fact, DisplayName("Critério 4: Fluxo Superado não recebe número")]
        public void SuperadoNaoRecebe()
        {
            var f = Fluxo();
            f.Superar(9, T0);

            f.AtribuirVersao(V("1.0.0")).IsSuccess.Should().BeFalse();
            f.Versao.Should().BeNull();
        }

        [Fact, DisplayName("Critério 4: um Fluxo novo nasce sem número")]
        public void NasceSemNumero() => Fluxo().Versao.Should().BeNull();

        [Fact, DisplayName("Tipo da mudança: minor <-> major antes de confirmar; mesmo tipo é sucesso sem efeito")]
        public void AlteraTipo()
        {
            var f = Fluxo(TipoMudanca.Minor);
            PrdAguardando(f);

            f.AlterarTipoDaMudanca(TipoMudanca.Major).IsSuccess.Should().BeTrue();
            f.TipoMudanca.Should().Be(TipoMudanca.Major);
            f.AlterarTipoDaMudanca(TipoMudanca.Major).IsSuccess.Should().BeTrue();
            f.TipoMudanca.Should().Be(TipoMudanca.Major);
        }

        [Fact, DisplayName("Tipo da mudança: travado depois de confirmado para produção")]
        public void TravaConfirmado()
        {
            var f = Fluxo();
            PrdAguardando(f);
            f.Etapa(EtapaDoFluxo.Prd).Confirmar(Quem, 999, true, null, T0.AddMinutes(1)).IsSuccess.Should().BeTrue();

            var r = f.AlterarTipoDaMudanca(TipoMudanca.Major);

            r.IsSuccess.Should().BeFalse();
            r.Errors[0].Code.Should().Be("fluxo.tipo-travado");
            f.TipoMudanca.Should().Be(TipoMudanca.Minor);
        }

        [Fact, DisplayName("Tipo da mudança: travado com número gravado e com Fluxo Superado")]
        public void TravaComNumeroOuSuperado()
        {
            var comNumero = Fluxo();
            comNumero.AtribuirVersao(V("1.0.0"));
            comNumero.AlterarTipoDaMudanca(TipoMudanca.Major).Errors[0].Code.Should().Be("fluxo.tipo-travado");

            var superado = Fluxo();
            superado.Superar(9, T0);
            superado.AlterarTipoDaMudanca(TipoMudanca.Major).Errors[0].Code.Should().Be("fluxo.tipo-travado");
        }

        [Fact, DisplayName("Tipo da mudança: valor fora do enum é erro de programação")]
        public void TipoInvalido()
        {
            var act = () => Fluxo().AlterarTipoDaMudanca((TipoMudanca)99);
            act.Should().Throw<ArgumentException>();
        }

        [Fact, DisplayName("Rótulo: colunas nascem vazias, tentativas 0")]
        public void RotuloNasceVazio()
        {
            var f = Fluxo();
            (f.RotuladoEm, f.RotuloFalhouEm, f.TentativasDeRotulo).Should().Be(((DateTime?)null, (DateTime?)null, 0));
        }

        [Fact, DisplayName("Rótulo: sucesso grava RotuladoEm e limpa a falha; falha grava RotuloFalhouEm; Reaplicar sobe a tentativa e zera a falha")]
        public void RotuloTransicoes()
        {
            var f = Fluxo();
            f.AtribuirVersao(V("1.0.0"));
            f.RegistrarRotuloFalhou(T0).IsSuccess.Should().BeTrue();
            f.RotuloFalhouEm.Should().Be(T0);

            f.PrepararReaplicacaoDoRotulo().IsSuccess.Should().BeTrue();
            (f.RotuloFalhouEm, f.TentativasDeRotulo).Should().Be(((DateTime?)null, 1));

            f.PrepararReaplicacaoDoRotulo().IsSuccess.Should().BeFalse("sem falha registrada não há o que reaplicar");

            f.RegistrarRotuloAplicado(T0.AddMinutes(1)).IsSuccess.Should().BeTrue();
            f.RotuladoEm.Should().Be(T0.AddMinutes(1));
            f.RegistrarRotuloFalhou(T0.AddMinutes(2)).IsSuccess.Should().BeTrue("já rotulado: ignora, idempotente");
            f.RotuloFalhouEm.Should().BeNull();
        }

        [Fact, DisplayName("Ação rotular: chave <app>:<fluxo>:rotular:producao:<tentativa>")]
        public void ChaveDaAcao()
        {
            Acao(0).ChaveIdempotencia.Should().Be("3:1:rotular:producao:0");
            Acao(2).ChaveIdempotencia.Should().Be("3:1:rotular:producao:2");
        }

        [Fact, DisplayName("Estado do rótulo: nao-aplicavel sem número ou com a flag desligada")]
        public void NaoAplicavel()
        {
            var f = Fluxo();
            EstadoDoRotulo.Calcular(f, null, flagLigada: true).Should().Be(EstadoRotulo.NaoAplicavel);

            f.AtribuirVersao(V("1.0.0"));
            EstadoDoRotulo.Calcular(f, null, flagLigada: false).Should().Be(EstadoRotulo.NaoAplicavel);
        }

        [Fact, DisplayName("Estado do rótulo: pendente (tem número, sem Ação) -> aplicando (Ação pedida/executando/confirmada) -> aplicado")]
        public void PendenteAplicandoAplicado()
        {
            var f = Fluxo();
            f.AtribuirVersao(V("1.0.0"));
            EstadoDoRotulo.Calcular(f, null, true).Should().Be(EstadoRotulo.Pendente);

            var a = Acao();
            EstadoDoRotulo.Calcular(f, a, true).Should().Be(EstadoRotulo.Aplicando);
            a.Iniciar(T0);
            EstadoDoRotulo.Calcular(f, a, true).Should().Be(EstadoRotulo.Aplicando);
            a.Confirmar(T0);
            EstadoDoRotulo.Calcular(f, a, true).Should().Be(EstadoRotulo.Aplicando, "pipeline criada, sem resultado");

            f.RegistrarRotuloAplicado(T0);
            EstadoDoRotulo.Calcular(f, a, true).Should().Be(EstadoRotulo.Aplicado);
        }

        [Fact, DisplayName("Estado do rótulo: falhou quando a Ação falhou ou RotuloFalhouEm; Reaplicar com Ação nova volta a aplicando")]
        public void Falhou()
        {
            var f = Fluxo();
            f.AtribuirVersao(V("1.0.0"));
            var a = Acao();
            a.Iniciar(T0);
            a.Falhar("acao-bot.falhou", T0);
            EstadoDoRotulo.Calcular(f, a, true).Should().Be(EstadoRotulo.Falhou);

            var g = Fluxo();
            g.AtribuirVersao(V("1.0.0"));
            var b = Acao();
            b.Iniciar(T0); b.Confirmar(T0);
            g.RegistrarRotuloFalhou(T0);
            EstadoDoRotulo.Calcular(g, b, true).Should().Be(EstadoRotulo.Falhou);

            g.PrepararReaplicacaoDoRotulo();
            EstadoDoRotulo.Calcular(g, Acao(1), true).Should().Be(EstadoRotulo.Aplicando);
        }
    }
}
