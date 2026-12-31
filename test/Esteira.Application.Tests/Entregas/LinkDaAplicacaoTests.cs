using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Application.Entregas.Queries.Obter;
using Esteira.Domain.Entregas;

namespace Esteira.Application.Tests.Entregas
{
    public class LinkDaAplicacaoTests
    {
        private const string Modelo = "https://{dominio}-{ambiente}.localhost:8444";

        [Theory, DisplayName("monta o endereço do Ambiente onde a Etapa já publicou")]
        [InlineData(EtapaDoFluxo.Qa, EstadoEtapa.AguardandoAprovacao, "https://valuto-qa.localhost:8444")]
        [InlineData(EtapaDoFluxo.Hml, EstadoEtapa.Concluido, "https://valuto-hml.localhost:8444")]
        [InlineData(EtapaDoFluxo.Prd, EstadoEtapa.Concluido, "https://valuto-production.localhost:8444")]
        public void Publicada(EtapaDoFluxo etapa, EstadoEtapa estado, string esperado)
            => LinkDaAplicacao.Montar(Modelo, "g/valuto/valuto-api", etapa, estado).Should().Be(esperado);

        [Theory, DisplayName("sem deploy, ou antes de confirmar a produção, não há link")]
        [InlineData(EtapaDoFluxo.Abertura, EstadoEtapa.Concluido)]
        [InlineData(EtapaDoFluxo.Qa, EstadoEtapa.Executando)]
        [InlineData(EtapaDoFluxo.Qa, EstadoEtapa.Falhou)]
        [InlineData(EtapaDoFluxo.Prd, EstadoEtapa.AguardandoAprovacao)]
        public void Nao_publicada(EtapaDoFluxo etapa, EstadoEtapa estado)
            => LinkDaAplicacao.Montar(Modelo, "g/valuto/valuto-api", etapa, estado).Should().BeNull();

        [Theory, DisplayName("modelo ausente, sem https ou com marcador desconhecido não vira link")]
        [InlineData(null)]
        [InlineData("http://{dominio}-{ambiente}.localhost")]
        [InlineData("https://{outro}.localhost")]
        public void Modelo_invalido(string? modelo)
            => LinkDaAplicacao.Montar(modelo, "g/valuto/valuto-api", EtapaDoFluxo.Qa, EstadoEtapa.Concluido).Should().BeNull();
    }
}
