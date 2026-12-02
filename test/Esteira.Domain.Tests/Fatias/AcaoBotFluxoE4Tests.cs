using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Fatias;

namespace Esteira.Domain.Tests.Fatias
{
    // E4.1 (Dados): TipoAcaoBot ganha as Ações do Fluxo; chave de idempotência com Fluxo e Ambiente; Fatia nula nas de Fluxo.
    [Trait("Fatia", "E4")]
    public class AcaoBotFluxoE4Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);

        [Theory, DisplayName("Chave de Ação de Fluxo: <app>:<fluxo>:<tipo>:<ambiente>:<tentativa>")]
        [InlineData(TipoAcaoBot.DispararFluxo, AmbienteDeploy.Qa, 0, "3:7:disparar-fluxo:qa:0")]
        [InlineData(TipoAcaoBot.Promover, AmbienteDeploy.Hml, 0, "3:7:promover:hml:0")]
        [InlineData(TipoAcaoBot.Promover, AmbienteDeploy.Producao, 1, "3:7:promover:producao:1")]
        [InlineData(TipoAcaoBot.Reexecutar, AmbienteDeploy.Hml, 2, "3:7:reexecutar:hml:2")]
        [InlineData(TipoAcaoBot.CancelarPipeline, AmbienteDeploy.Qa, 0, "3:7:cancelar-pipeline:qa:0")]
        public void Chave(TipoAcaoBot tipo, AmbienteDeploy ambiente, int tentativa, string esperada)
        {
            var r = AcaoBotEntity.CriarDeFluxo(3, 11, 7, tipo, ambiente, tentativa, 5, T0);

            r.IsSuccess.Should().BeTrue();
            var a = r.Value;
            (a.ChaveIdempotencia, a.FatiaCodigo, a.FluxoId, a.Ambiente, a.Tipo, a.Estado, a.AplicacaoId, a.ProjetoId)
                .Should().Be((esperada, (string?)null, (long?)7, (AmbienteDeploy?)ambiente, tipo, EstadoAcaoBot.Pedida, 3L, 11L));
        }

        [Fact, DisplayName("Ação de Fluxo só aceita os tipos de Fluxo; comentar-atalho e os de MR têm criação própria")]
        public void SoTiposDeFluxo()
        {
            var act = () => AcaoBotEntity.CriarDeFluxo(3, 11, 7, TipoAcaoBot.Aprovar, AmbienteDeploy.Qa, 0, 5, T0);

            act.Should().Throw<ArgumentException>();
        }

        [Fact, DisplayName("comentar-atalho é Ação de MR da Fatia: exige comentário e usa a chave por Fatia e MR")]
        public void ComentarAtalho()
        {
            var r = AcaoBotEntity.Criar(3, "B2", 11, 42, TipoAcaoBot.ComentarAtalho, 0, null, 5, "Ordenado por X, motivo Y, usado por Z", T0);

            r.IsSuccess.Should().BeTrue();
            r.Value.ChaveIdempotencia.Should().Be("3:B2:comentar-atalho:11:42:0");

            AcaoBotEntity.Criar(3, "B2", 11, 42, TipoAcaoBot.ComentarAtalho, 0, null, 5, null, T0).IsSuccess.Should().BeFalse();
        }

        [Fact, DisplayName("review E4: reexecutar Confirmada cuja pipeline nova morreu antes da Etapa vira Falhou (solta a trava) com o código")]
        public void ReexecucaoConfirmadaSolta()
        {
            var a = AcaoBotEntity.CriarDeFluxo(3, 11, 7, TipoAcaoBot.Reexecutar, AmbienteDeploy.Hml, 1, 5, T0).Value;
            a.Iniciar(T0).IsSuccess.Should().BeTrue();
            a.Confirmar(T0).IsSuccess.Should().BeTrue();

            var r = a.SoltarReexecucao("reexecucao.pipeline-nova-falhou", T0.AddMinutes(3));

            r.IsSuccess.Should().BeTrue();
            (a.Estado, a.CodigoErro, a.AtualizadaEm).Should().Be((EstadoAcaoBot.Falhou, "reexecucao.pipeline-nova-falhou", T0.AddMinutes(3)));
        }

        [Theory, DisplayName("review E4: SoltarReexecucao só vale para reexecutar Confirmada")]
        [InlineData(TipoAcaoBot.Reexecutar, false)]
        [InlineData(TipoAcaoBot.Promover, true)]
        public void SoltarSoDaConfirmadaDeReexecutar(TipoAcaoBot tipo, bool confirmar)
        {
            var a = AcaoBotEntity.CriarDeFluxo(3, 11, 7, tipo, AmbienteDeploy.Hml, 1, 5, T0).Value;
            if (confirmar)
            {
                a.Iniciar(T0).IsSuccess.Should().BeTrue();
                a.Confirmar(T0).IsSuccess.Should().BeTrue();
            }

            var r = a.SoltarReexecucao("x", T0);

            r.IsSuccess.Should().BeFalse();
            r.Errors[0].Code.Should().Be("acao-bot.transicao-invalida");
            a.Estado.Should().Be(confirmar ? EstadoAcaoBot.Confirmada : EstadoAcaoBot.Pedida);
        }

        [Fact, DisplayName("Os tipos de MR de antes seguem iguais: chave e regra do comentário")]
        public void ComportamentoAnteriorIntacto()
        {
            AcaoBotEntity.Criar(3, "B2", 11, 42, TipoAcaoBot.Aprovar, 0, null, 5, null, T0).Value.ChaveIdempotencia
                .Should().Be("3:B2:aprovar:11:42:0");
            AcaoBotEntity.Criar(3, "B2", 11, 42, TipoAcaoBot.Aprovar, 0, null, 5, "x", T0).IsSuccess.Should().BeFalse();
        }
    }
}
