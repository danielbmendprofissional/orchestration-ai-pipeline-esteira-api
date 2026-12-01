using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Domain.Entregas;

namespace Esteira.Domain.Tests.Entregas
{
    // E4.1 (Dados): registro de Deploy por Etapa×Destino; o estado da Etapa continua vindo da pipeline mãe.
    [Trait("Fatia", "E4")]
    public class DeployE4Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);

        [Fact, DisplayName("Deploy nasce executando, com Destino, Ordem e sem pipeline filha")]
        public void Nasce()
        {
            var d = DeployEntity.Criar(4, "cluster-a", 1, T0).Value!;

            (d.EtapaFluxoId, d.Destino, d.Ordem, d.Estado, d.PipelineGitLabId, d.AtualizadoEm)
                .Should().Be((4L, "cluster-a", 1, EstadoDeploy.Executando, (long?)null, T0));
        }

        [Fact, DisplayName("Deploy exige Destino e Ordem não negativa")]
        public void Validacao()
        {
            DeployEntity.Criar(4, " ", 1, T0).IsSuccess.Should().BeFalse();
            DeployEntity.Criar(4, "a", -1, T0).IsSuccess.Should().BeFalse();
        }

        [Theory, DisplayName("Pipeline filha: success -> concluido, failed -> falhou, canceled -> cancelado")]
        [InlineData("success", EstadoDeploy.Concluido)]
        [InlineData("failed", EstadoDeploy.Falhou)]
        [InlineData("canceled", EstadoDeploy.Cancelado)]
        public void Status(string status, EstadoDeploy esperado)
        {
            var d = DeployEntity.Criar(4, "a", 0, T0).Value!;

            d.AplicarStatusDaPipeline(status, 77, T0.AddMinutes(1)).IsSuccess.Should().BeTrue();

            (d.Estado, d.PipelineGitLabId, d.AtualizadoEm).Should().Be((esperado, (long?)77, T0.AddMinutes(1)));
        }

        [Fact, DisplayName("Pipeline filha running/pending não muda o estado; evento mais antigo é descartado")]
        public void SemMudanca()
        {
            var d = DeployEntity.Criar(4, "a", 0, T0).Value!;

            d.AplicarStatusDaPipeline("running", 77, T0.AddMinutes(1)).IsSuccess.Should().BeTrue();
            d.Estado.Should().Be(EstadoDeploy.Executando);

            d.AplicarStatusDaPipeline("success", 77, T0.AddMinutes(2));
            d.AplicarStatusDaPipeline("failed", 77, T0.AddMinutes(1)).IsSuccess.Should().BeFalse();
            d.Estado.Should().Be(EstadoDeploy.Concluido);
        }

        [Fact, DisplayName("Reexecutar o Destino volta o Deploy a executando com a nova pipeline")]
        public void Reiniciar()
        {
            var d = DeployEntity.Criar(4, "a", 0, T0).Value!;
            d.AplicarStatusDaPipeline("failed", 77, T0.AddMinutes(1));

            d.Reiniciar(88, T0.AddMinutes(5)).IsSuccess.Should().BeTrue();

            (d.Estado, d.PipelineGitLabId).Should().Be((EstadoDeploy.Executando, (long?)88));
        }
    }
}
