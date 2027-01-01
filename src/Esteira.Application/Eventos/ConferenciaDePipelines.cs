using System.Text.Json;
using Esteira.Application.Interfaces.Integracoes;
using Microsoft.Extensions.Logging;

namespace Esteira.Application.Eventos
{
    // Pipeline cujo fim a Esteira ainda espera. Só identificadores e caminhos já cadastrados.
    // SoSucesso: a pipeline já terminou com aviso; só interessa o dia em que o retry dela passar.
    public sealed record PipelinePendente(string Caminho, string GrupoCaminho, long ProjetoGitLabId, long PipelineId, bool SoSucesso = false);

    // Porta de leitura: Etapas executando, Ações `liberar`/`aplicar-flags`/`reverter` executando e rótulos sem resultado.
    // O `abrir-review` fica fora: tem a própria ConsultaDePipelines, com prazo.
    public interface IPipelinesPendentesQuery
    {
        Task<IReadOnlyList<PipelinePendente>> ListarAsync(CancellationToken cancellationToken = default);
    }

    // Reserva do webhook, para quando o GitLab não alcança a API ou desativa o hook: lê o status no GitLab (só leitura, com o
    // token do bot do grupo) e entrega ao mesmo tratador do webhook, que é quem decide e é idempotente. Só o status final passa.
    // Não trata a pipeline filha de cada Destino (Deploy), que só o webhook informa.
    public sealed class ConferenciaDePipelines(IGitLab gitlab, ITratadorDeWebhookGitLab tratador, ILogger<ConferenciaDePipelines> log)
    {
        private static readonly string[] StatusFinais = ["success", "failed", "canceled"];

        public async Task ConferirAsync(PipelinePendente pendente, CancellationToken cancellationToken = default)
        {
            var pipeline = await gitlab.ObterPipelineAsync(pendente.GrupoCaminho, pendente.ProjetoGitLabId, pendente.PipelineId, cancellationToken);
            if (!pipeline.IsSuccess)
            {
                log.LogWarning("Pipeline {Pipeline}: não lida ({Codigo}); tenta na próxima volta.", pendente.PipelineId, pipeline.Errors[0].Code);
                return;
            }

            var status = pipeline.Value.Status;
            if (!StatusFinais.Contains(status) || (pendente.SoSucesso && status != "success"))
                return;

            var corpo = JsonSerializer.Serialize(new
            {
                project = new { path_with_namespace = pendente.Caminho },
                object_attributes = new { id = pendente.PipelineId, status }
            });

            var tratado = await tratador.TratarAsync(TratadorDeWebhookGitLab.EventoPipeline, corpo, cancellationToken);
            if (!tratado.IsSuccess)
                log.LogWarning("Pipeline {Pipeline}: não aplicada ({Codigo}); tenta na próxima volta.", pendente.PipelineId, tratado.Errors.FirstOrDefault()?.Code);
        }
    }
}
