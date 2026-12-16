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
        // Chave <app>:<fluxo>:ler-flags:producao:<tentativa>: a primeira tentativa livre a partir da contagem (cada leitura incompleta deixa a sua).
        public static async Task<AcaoBotEntity?> PedirAsync(
            IAcaoBotRepositorio acoes, IPublishEndpoint publicador, long aplicacaoId, long projetoId, long fluxoId, long pessoaId, DateTime agora, CancellationToken ct)
        {
            // Parte da contagem de leituras do Fluxo (as tentativas são sequenciais): uma consulta e, em geral, uma só checagem da chave;
            // o laço só anda se a chave já existir (corrida ou lacuna).
            var tentativa = await acoes.ContarDoFluxoAsync(fluxoId, TipoAcaoBot.LerFlags, ct);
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
