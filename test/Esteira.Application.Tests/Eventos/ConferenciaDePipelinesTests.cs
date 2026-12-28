using AwesomeAssertions;
using Esteira.Application.Eventos;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Domain.Common.Resultados;
using Microsoft.Extensions.Logging.Testing;
using NSubstitute;

namespace Esteira.Application.Tests.Eventos
{
    // Reserva do webhook: o status final lido no GitLab chega ao mesmo tratador; o resto não grava nada.
    public class ConferenciaDePipelinesTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private static readonly PipelinePendente Pendente = new("valuto/api", "valuto", 72, 9501);

        private readonly IGitLab _gitlab = Substitute.For<IGitLab>();
        private readonly ITratadorDeWebhookGitLab _tratador = Substitute.For<ITratadorDeWebhookGitLab>();

        private ConferenciaDePipelines Conferencia => new(_gitlab, _tratador, new FakeLogger<ConferenciaDePipelines>());

        private void GitLabResponde(Result<PipelineGitLabDto> resposta)
            => _gitlab.ObterPipelineAsync("valuto", 72, 9501, Arg.Any<CancellationToken>()).Returns(resposta);

        [Theory]
        [InlineData("success")]
        [InlineData("failed")]
        [InlineData("canceled")]
        public async Task Status_final_vai_ao_tratador_do_webhook(string status)
        {
            GitLabResponde(Result<PipelineGitLabDto>.Sucesso(new PipelineGitLabDto(9501, status)));
            _tratador.TratarAsync(default, default!, default).ReturnsForAnyArgs(Result.Sucesso());

            await Conferencia.ConferirAsync(Pendente, Ct);

            var corpo = (string)_tratador.ReceivedCalls().Single().GetArguments()[1]!;
            corpo.Should().Be("{\"project\":{\"path_with_namespace\":\"valuto/api\"},\"object_attributes\":{\"id\":9501,\"status\":\"" + status + "\"}}");
        }

        [Theory]
        [InlineData("created")]
        [InlineData("pending")]
        [InlineData("running")]
        [InlineData("manual")]
        public async Task Em_andamento_nao_chega_ao_tratador(string status)
        {
            GitLabResponde(Result<PipelineGitLabDto>.Sucesso(new PipelineGitLabDto(9501, status)));

            await Conferencia.ConferirAsync(Pendente, Ct);

            _tratador.ReceivedCalls().Should().BeEmpty();
        }

        [Fact]
        public async Task GitLab_com_erro_nao_chega_ao_tratador()
        {
            GitLabResponde(Result<PipelineGitLabDto>.Falha(new Erro("gitlab.indisponivel", "x", TipoErro.Failure)));

            await Conferencia.ConferirAsync(Pendente, Ct);

            _tratador.ReceivedCalls().Should().BeEmpty();
        }
    }
}
