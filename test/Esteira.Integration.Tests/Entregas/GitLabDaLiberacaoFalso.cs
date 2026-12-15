using Esteira.Application.Interfaces.Integracoes;
using Esteira.Domain.Common.Resultados;
using NSubstitute;

namespace Esteira.Integration.Tests.Entregas
{
    // E7.3: o consumer da Ação `liberar` agora executa de verdade (cria o trigger token e a pipeline). A fila do RabbitMQ é compartilhada entre os
    // hosts de teste da mesma execução, então QUALQUER host pode consumir a Ação de outro teste: todo IGitLab falso que sobe com Features:E7
    // precisa responder igual. O id da pipeline é global e crescente (nunca repete entre hosts).
    internal static class GitLabDaLiberacaoFalso
    {
        private static long _proximaPipeline = 9_600_000;

        public static long ProximaPipeline() => Interlocked.Increment(ref _proximaPipeline);

        public static IGitLab Novo() => Configurar(Substitute.For<IGitLab>());

        public static IGitLab Configurar(IGitLab gitlab)
        {
            gitlab.CriarTriggerTokenAsync(default!, default, default!, default).ReturnsForAnyArgs(_ => Result<TriggerTokenGitLabDto>.Sucesso(new TriggerTokenGitLabDto(1, "trg")));
            gitlab.ApagarTriggerTokenAsync(default!, default, default, default).ReturnsForAnyArgs(_ => Result.Sucesso());
            gitlab.CriarPipelinePorTriggerAsync(default!, default, default!, default!, default!, default)
                .ReturnsForAnyArgs(_ => Result<long>.Sucesso(ProximaPipeline()));
            return gitlab;
        }
    }
}
