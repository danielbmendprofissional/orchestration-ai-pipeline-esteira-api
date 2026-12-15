using Esteira.Application.Common.Extensions;
using Esteira.Application.Fatias.Decisoes;
using Esteira.Application.Interfaces.Fatias;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Fatias;
using MassTransit;

namespace Esteira.Application.Entregas.Liberacao
{
    // E7.5: grava a Ação `ler-flags` (pipeline `flag` com FLAG_READ_ONLY=true) do Projeto e a põe no outbox. Compartilhado pelo leitor periódico e
    // pelo fim de uma aplicação bem-sucedida. Só adiciona e publica: quem chama confirma a transação.
    internal static class PedidoDeLeituraDeFlags
    {
        // Chave <app>:<fluxo>:ler-flags:producao:<tentativa>: pega a primeira tentativa livre (cada leitura incompleta deixa a sua).
        public static async Task<AcaoBotEntity?> PedirAsync(
            IAcaoBotRepositorio acoes, IPublishEndpoint publicador, long aplicacaoId, long projetoId, long fluxoId, long pessoaId, DateTime agora, CancellationToken ct)
        {
            var tentativa = 0;
            while (await acoes.ObterPorChaveAsync(
                AcaoBotEntity.MontarChaveDeFluxo(aplicacaoId, fluxoId, TipoAcaoBot.LerFlags, AmbienteDeploy.Producao, tentativa), ct) is not null)
                tentativa++;

            var acao = AcaoBotEntity.CriarDeFluxo(aplicacaoId, projetoId, fluxoId, TipoAcaoBot.LerFlags, AmbienteDeploy.Producao, tentativa, pessoaId, agora);
            if (!acao.IsSuccess)
                return null;

            await acoes.AdicionarAsync(acao.Value, ct);
            await publicador.Publish(
                new AcaoBotPedida(acao.Value.PublicId, EnumKebab.Texto(TipoAcaoBot.LerFlags), string.Empty, acao.Value.ChaveIdempotencia), ct);
            return acao.Value;
        }
    }
}
