using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Fatias;

namespace Esteira.Domain.Tests.Fatias
{
    // E7.1 (Dados): TipoAcaoBot ganha Liberar, AplicarFlags e LerFlags, Ações do Fluxo sem Fatia (a lista de Fatias vai no corpo).
    [Trait("Fatia", "E7")]
    public class AcaoBotLiberacaoE7Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc);

        [Theory, DisplayName("Chave: <app>:<fluxo>:<tipo>:producao:<tentativa>, sem Fatia, com a lista no corpo")]
        [InlineData(TipoAcaoBot.Liberar, 0, "3:7:liberar:producao:0")]
        [InlineData(TipoAcaoBot.AplicarFlags, 2, "3:7:aplicar-flags:producao:2")]
        [InlineData(TipoAcaoBot.LerFlags, 1, "3:7:ler-flags:producao:1")]
        public void Chave(TipoAcaoBot tipo, int tentativa, string esperada)
        {
            var r = AcaoBotEntity.CriarDeFluxo(3, 11, 7, tipo, AmbienteDeploy.Producao, tentativa, 5, T0, comentario: "B2,B3");

            r.IsSuccess.Should().BeTrue();
            (r.Value.ChaveIdempotencia, r.Value.FatiaCodigo, r.Value.FluxoId, r.Value.Comentario, r.Value.Estado)
                .Should().Be((esperada, (string?)null, (long?)7, (string?)"B2,B3", EstadoAcaoBot.Pedida));
        }

        [Theory, DisplayName("Os tipos novos não se criam como Ação de MR")]
        [InlineData(TipoAcaoBot.Liberar)]
        [InlineData(TipoAcaoBot.AplicarFlags)]
        [InlineData(TipoAcaoBot.LerFlags)]
        public void NaoSaoDeMr(TipoAcaoBot tipo)
        {
            var act = () => AcaoBotEntity.Criar(3, "B2", 11, 1, tipo, 0, null, 5, null, T0);

            act.Should().Throw<ArgumentException>();
        }
    }
}
