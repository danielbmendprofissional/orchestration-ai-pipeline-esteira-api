using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Resultados;

namespace Esteira.Domain.Entregas
{
    // Persistido como texto em kebab-case (executando, concluido...).
    public enum EstadoDeploy { Executando, Concluido, Falhou, Cancelado }

    // E4: uma linha por Etapa×Destino (índice único EtapaFluxoId+Destino). O estado da Etapa continua vindo da pipeline mãe;
    // o Deploy existe para mostrar e reexecutar por Destino.
    public sealed class DeployEntity : EntityBase
    {
        private DeployEntity() { }

        public long EtapaFluxoId { get; private set; }
        public string Destino { get; private set; } = default!;
        public int Ordem { get; private set; }
        public EstadoDeploy Estado { get; private set; }
        // Pipeline filha do Destino; nula até o webhook informar.
        public long? PipelineGitLabId { get; private set; }
        public DateTime AtualizadoEm { get; private set; }

        public static Result<DeployEntity> Criar(long etapaFluxoId, string destino, int ordem, DateTime em)
        {
            if (string.IsNullOrWhiteSpace(destino) || ordem < 0)
                return new Erro("deploy.invalido", "Informe o Destino e uma ordem não negativa.", TipoErro.Validation);

            return Result<DeployEntity>.Sucesso(new DeployEntity
            {
                EtapaFluxoId = etapaFluxoId,
                Destino = destino.Trim(),
                Ordem = ordem,
                Estado = EstadoDeploy.Executando,
                AtualizadoEm = em
            });
        }

        // Webhook da pipeline filha: success -> concluido, failed -> falhou, canceled -> cancelado; outro status não muda nada.
        // Evento mais antigo que o último aplicado é descartado.
        public Result AplicarStatusDaPipeline(string? status, long pipelineId, DateTime eventoEm)
        {
            if (eventoEm < AtualizadoEm)
                return Result.Falha(new Erro("deploy.evento-antigo", "O evento é mais antigo que o último aplicado ao Deploy.", TipoErro.Conflict));

            EstadoDeploy? novo = status switch
            {
                "success" => EstadoDeploy.Concluido,
                "failed" => EstadoDeploy.Falhou,
                "canceled" => EstadoDeploy.Cancelado,
                _ => null
            };
            if (novo is null)
                return Result.Sucesso();

            Estado = novo.Value;
            PipelineGitLabId = pipelineId;
            AtualizadoEm = eventoEm;
            return Result.Sucesso();
        }

        // Sem o webhook da filha: a pipeline mãe espera os Destinos, então o fim dela encerra o que ainda está executando.
        // A pipeline filha continua desconhecida e AtualizadoEm não muda, para o webhook da filha, se chegar depois, prevalecer.
        public void EncerrarPelaMae(string? status)
        {
            if (Estado != EstadoDeploy.Executando)
                return;

            EstadoDeploy? novo = status switch
            {
                "success" => EstadoDeploy.Concluido,
                "failed" => EstadoDeploy.Falhou,
                "canceled" => EstadoDeploy.Cancelado,
                _ => null
            };
            if (novo is null)
                return;

            Estado = novo.Value;
        }

        // Reexecutar o Destino: volta a executando com a nova pipeline filha.
        public Result Reiniciar(long? pipelineId, DateTime em)
        {
            Estado = EstadoDeploy.Executando;
            PipelineGitLabId = pipelineId;
            AtualizadoEm = em;
            return Result.Sucesso();
        }
    }
}
